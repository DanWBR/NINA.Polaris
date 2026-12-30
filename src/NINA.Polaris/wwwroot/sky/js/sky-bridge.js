/*
 * sky-bridge.js — postMessage RPC between the Polaris main app and
 * the stellarium-web-engine sub-application.
 *
 * SWE-1 scope (this commit): WebGL detection + initial { type: "ready" }
 * handshake. No engine wired yet — SWE-2 plugs in StelWebEngine(),
 * SWE-3 wires data sources, SWE-4 handles observer/look-at/search RPC,
 * SWE-5 adds FOV-overlay + drag-to-frame messages.
 *
 * Message protocol (parent → iframe):
 *   { type: "set-observer", lat, lng }       (degrees)
 *   { type: "set-time", utc }                (epoch ms)
 *   { type: "look-at", raDeg, decDeg, fovDeg? }
 *   { type: "search", query }
 *   { type: "get-center" }                   (replies "center")
 *   { type: "set-fov-overlays", mount, target }
 *   { type: "set-alignment-markers", target, actual, drawLine? }  // RDPA-3
 *   { type: "set-drag-mode", mode }          ("free" | "fixed-target")
 *
 * Message protocol (iframe → parent):
 *   { type: "ready", version, webgl }
 *   { type: "search-result", query, result }
 *   { type: "center", raDeg, decDeg, fovDeg }
 *   { type: "map-click", raDeg, decDeg, objectName }
 *   { type: "webgl-unavailable" }
 *
 * The parent (Polaris app.js) installs a `message` listener on window
 * and forwards relevant calls; it also keeps the iframe handle so it
 * can postMessage targeted at this sub-app.
 *
 * This file is loaded by /sky/index.html and runs in the iframe's
 * own document. It only touches APIs available on the engine; nothing
 * here imports or depends on the main app's code.
 */
(function () {
    'use strict';

    var BRIDGE_VERSION = '0.9.0-swe5';

    // -----------------------------------------------------------------
    // CRITICAL: stellarium-web-engine's emscripten layer can't resolve
    // relative URLs in addDataSource — see comment in
    // external/stellarium-web-engine/apps/simple-html/stellarium-web-engine.html
    // around its getBaseUrl(): "at the moment emscripten doesn't
    // support relative url properly". A relative 'data/skydata/' will
    // silently 404 against some internal base and the engine renders
    // an empty sky with no console error.
    //
    // Build the absolute URL of the directory holding /sky/index.html
    // and prepend it ourselves. window.location.href returns e.g.
    // "http://host:5000/sky/" (or "http://host:5000/sky/index.html");
    // strip the final segment and re-append a slash so the join with
    // 'data/skydata/' yields a clean absolute URL.
    // -----------------------------------------------------------------
    function skyBaseUrl() {
        var url = window.location.href.split('/');
        // Last segment is "" (when href ends with "/") or "index.html" —
        // either way we want everything *before* that final slash.
        url.pop();
        return url.join('/') + '/';
    }

    // SWE-3: where the engine looks for HiPS data. Default is the
    // bundled local copy under wwwroot/sky/data/skydata/ — the same
    // test-skydata tree that ships inside the stellarium-web-engine
    // submodule (apps/test-skydata/). ~4.6MB total, includes:
    //
    //   stars/        Hipparcos + Tycho HiPS pyramid (Norder 0-N .eph)
    //   dso/          NGC / IC / Messier DSO HiPS
    //   surveys/      milkyway + sso/moon + sso/sun image surveys
    //   landscapes/   guereins horizon panorama
    //   skycultures/  IAU western constellations + names
    //   mpcorb.dat    Minor Planet Center asteroid elements
    //   CometEls.txt  comet orbital elements
    //   tle_satellite.jsonl.gz  satellite TLEs (optional)
    //
    // Earlier defaults pointed at https://d3ufh70wg9uzo4.cloudfront.net/skydata/
    // (the CloudFront bucket we found referenced in stellarium-web.org's
    // webpack chunk). That URL turned out to host the stellarium-web.org
    // SPA itself, not a HiPS data mirror — every probe came back with the
    // same 2894-byte SPA index.html, so the engine got HTML instead of
    // .eph tile bytes and silently rendered an empty sky.
    //
    // Override by setting window.__skyDataBase BEFORE this script
    // loads — e.g. to point at an external HiPS mirror:
    //   window.__skyDataBase = 'https://example.com/skydata/';
    //
    // NOTE: always resolved through skyBaseUrl() above so the engine
    // sees an absolute URL even when the caller passes a relative one.
    // Engine fetches break otherwise (emscripten relative-URL bug).
    var _skydataRaw = window.__skyDataBase || 'data/skydata/';
    var SKYDATA_BASE = /^https?:\/\//.test(_skydataRaw)
        ? _skydataRaw
        : skyBaseUrl() + _skydataRaw;

    // -----------------------------------------------------------------
    // WebGL detection.
    //
    // The engine ships in SWE-2; until then we just probe the canvas
    // ahead of time and warn the parent early if the browser has no
    // WebGL2. Probing both webgl2 (preferred — engine targets it) and
    // webgl (so we can later print a clearer "WebGL1 but engine needs 2"
    // message instead of a generic failure).
    // -----------------------------------------------------------------
    function detectWebGL() {
        // CRITICAL: don't probe the real #stel-canvas. Once a canvas
        // is associated with a graphics context, subsequent getContext
        // calls with a different `contextType` return null. The
        // engine's getContext('webgl2') would then come back undefined
        // and __glGenObject would crash with:
        //   Cannot read properties of undefined (reading 'createTexture')
        //
        // Use a throwaway off-DOM canvas for the capability probe.
        var probe = document.createElement('canvas');
        var gl2 = null, gl1 = null;
        try { gl2 = probe.getContext('webgl2'); } catch (e) { /* swallow */ }
        try { gl1 = probe.getContext('webgl') || probe.getContext('experimental-webgl'); }
        catch (e) { /* swallow */ }
        // Drop the throwaway — GC reclaims it once the function returns.
        return { webgl: !!gl1 || !!gl2, webgl2: !!gl2 };
    }

    function setStatus(text) {
        var el = document.getElementById('sky-status');
        if (!el) return;
        if (text === null) {
            el.style.display = 'none';
        } else {
            el.style.display = 'flex';
            var msg = el.querySelector('.msg');
            if (msg) msg.textContent = text;
        }
    }

    function postToParent(msg) {
        // window.parent is the Polaris main app. Same-origin (iframe
        // sandbox allows it), so we don't need to lock down targetOrigin
        // for security here — but use '*' so any embedding works (admin
        // tools, future relay deployments).
        try {
            window.parent.postMessage(msg, '*');
        } catch (e) {
            console.warn('[Sky] postMessage to parent failed', e);
        }
    }

    // Point the background imagery slot (engine's `dss` HiPS module) at a
    // survey. remoteUrl is the CDS/alasky HiPS root; localUrl (optional)
    // is a bundled offline pyramid for the same survey. Offline-first
    // logic mirrors the original DSS hookup: probe CDS (short timeout),
    // use it when reachable, else fall back to the local bundle. Used
    // both for the initial DSS default AND the parent's 'set-sky-survey'
    // message (the HiPS survey picker). The engine's dss module is a
    // single-survey HiPS holder, so this swaps the background in place —
    // the user's pan/zoom/time are preserved (no iframe reload).
    function swapSkySurvey(core, remoteUrl, localUrl) {
        if (!core || !core.dss || !remoteUrl) return;
        var probeRemote = function () {
            return Promise.race([
                fetch(remoteUrl + '/properties',
                      { method: 'GET', cache: 'no-store', mode: 'cors' })
                    .then(function (r) { return !!(r && r.ok); })
                    .catch(function () { return false; }),
                new Promise(function (res) { setTimeout(function () { res(false); }, 3500); })
            ]);
        };
        probeRemote().then(function (remoteOk) {
            if (remoteOk) return remoteUrl;
            if (!localUrl) return remoteUrl;   // survey has no offline bundle
            return fetch(localUrl + '/properties', { method: 'GET' })
                .then(function (r) { return r && r.ok ? localUrl : remoteUrl; })
                .catch(function () { return remoteUrl; });
        }).then(function (url) {
            try {
                core.dss.addDataSource({ url: url });
                core.dss.visible = true;
                var isLocal = !!(localUrl && url === localUrl);
                console.log('[Sky] survey source: '
                    + (isLocal ? 'LOCAL bundle (CDS unreachable)' : 'remote CDS') + ' ' + url);
                postToParent({
                    type: 'dss-source',
                    source: isLocal ? 'local' : 'remote',
                    __from: 'sky-bridge'
                });
            } catch (e) { console.warn('[Sky] survey register failed:', e); }
        });
    }

    // -----------------------------------------------------------------
    // SWE-4: postMessage RPC handlers — observer, time, look-at,
    // search, get-center. All map onto stellarium-web-engine's
    // documented JS surface (apps/simple-html/tests.js is the canonical
    // reference, verified against the actual upstream submodule).
    //
    // Engine uses radians everywhere; we convert at the boundary so the
    // parent app stays in degrees and JS Dates. stel.D2R is the constant.
    // -----------------------------------------------------------------

    // Look up an object by name. Engine accepts "M31", "NAME M31",
    // "NAME Sun", "Jupiter", etc. Returns null if not found.
    function skyFindObject(query) {
        if (!window.__stel) return null;
        var stel = window.__stel;
        // Try a few common name variants the engine knows.
        var candidates = [query, 'NAME ' + query];
        // M-, NGC-, IC- catalogs are recognised by the engine literally;
        // try the canonical form first so 'M31' resolves before 'NAME M31'.
        for (var i = 0; i < candidates.length; i++) {
            var obj = stel.getObj(candidates[i]);
            if (obj) return obj;
        }
        return null;
    }

    // Extract RA/Dec (degrees, ICRS-J2000) + magnitude from an engine
    // object. Mirrors what the upstream selected-object-info component
    // does. Returns { raDeg, decDeg, magnitude, name } or null.
    function skyObjectInfo(obj) {
        if (!obj || !window.__stel) return null;
        var stel = window.__stel;
        try {
            var obs = stel.core.observer;
            // ICRF gives RA/Dec without aberration; CIRS is current
            // intermediate (apparent). UI prefers ICRS so it matches
            // catalog values shown elsewhere in Polaris.
            var icrf = obj.getInfo('radec', obs);
            var radec = stel.c2s(icrf);
            var raDeg = stel.anp(radec[0]) / stel.D2R;
            var decDeg = stel.anpm(radec[1]) / stel.D2R;
            var vmag = null;
            try { vmag = obj.getInfo('VMAG'); } catch (e) { /* not all objects have it */ }
            var name = (obj.designations && obj.designations()[0]) || '';
            name = name.replace(/^NAME /, '');
            return { raDeg: raDeg, decDeg: decDeg, magnitude: vmag, name: name };
        } catch (e) {
            console.warn('[Sky] skyObjectInfo failed:', e);
            return null;
        }
    }

    // Aim the camera at an RA/Dec (ICRS, degrees). Mirrors the
    // sw_helpers.setSweObjAsSelection pattern — preferred path is
    // pointAndLock on a named object so the engine follows it as time
    // advances. Falls back to setting observer.yaw/pitch directly when
    // we don't have an object to lock to.
    // Holds the requestAnimationFrame id of any in-flight
    // bridge-side pan tween, so a fresh skyLookAt or a manual
    // drag can abort it.
    var __panRAF = 0;

    // Cancel any in-flight smooth-pan tween. Exposed via
    // skyAbortPan() so the drag handler can stop the animation
    // the moment the user grabs the canvas.
    function skyAbortPan() {
        if (__panRAF) {
            try { cancelAnimationFrame(__panRAF); }
            catch (e) { /* ignore */ }
            __panRAF = 0;
        }
    }

    // Precess equatorial coordinates between J2000.0 and the equinox of
    // date. The catalogue feeds us ICRS/J2000 RA/Dec, but the manual
    // RA/Dec<->altaz math below uses apparent sidereal time (equinox of
    // date). Skipping precession left the viewport centre off by the full
    // J2000->now precession -- ~0.36 deg at dec -16 over 26 years, about
    // one small-FOV frame, the "search lands beside the object" bug.
    //
    // Rigorous rotation via the IAU 1976 precession angles (Lieske 1977;
    // Meeus, Astronomical Algorithms, Ch. 21). toDate=true precesses
    // J2000 -> date (for look-at), toDate=false precesses date -> J2000
    // (for reading the centre / map clicks back as ICRS).
    function precessRaDec(raDeg, decDeg, mjd, toDate) {
        var D2R = Math.PI / 180.0;
        // Centuries of TT from J2000.0. UTC vs TT (~70 s) is negligible
        // against precession at this precision.
        var T = (mjd - 51544.5) / 36525.0;
        var sec2rad = D2R / 3600.0;
        var zeta  = (2306.2181 * T + 0.30188 * T * T + 0.017998 * T * T * T) * sec2rad;
        var z     = (2306.2181 * T + 1.09468 * T * T + 0.018203 * T * T * T) * sec2rad;
        var theta = (2004.3109 * T - 0.42665 * T * T - 0.041833 * T * T * T) * sec2rad;
        var a0 = raDeg * D2R, d0 = decDeg * D2R;
        var A, B, C, ra, dec;
        if (toDate) {
            A = Math.cos(d0) * Math.sin(a0 + zeta);
            B = Math.cos(theta) * Math.cos(d0) * Math.cos(a0 + zeta) - Math.sin(theta) * Math.sin(d0);
            C = Math.sin(theta) * Math.cos(d0) * Math.cos(a0 + zeta) + Math.cos(theta) * Math.sin(d0);
            ra = Math.atan2(A, B) + z;
        } else {
            // Inverse rotation (transpose): swap zeta<->z and negate theta.
            A = Math.cos(d0) * Math.sin(a0 - z);
            B = Math.cos(theta) * Math.cos(d0) * Math.cos(a0 - z) + Math.sin(theta) * Math.sin(d0);
            C = Math.cos(theta) * Math.sin(d0) - Math.sin(theta) * Math.cos(d0) * Math.cos(a0 - z);
            ra = Math.atan2(A, B) - zeta;
        }
        if (C > 1) C = 1; if (C < -1) C = -1;
        dec = Math.asin(C);
        var TWO_PI = 2 * Math.PI;
        ra = ((ra % TWO_PI) + TWO_PI) % TWO_PI;
        return [ra / D2R, dec / D2R];
    }

    function skyLookAt(raDeg, decDeg, fovDeg, objHint) {
        if (!window.__stel) return false;
        var stel = window.__stel;
        try {
            // Cancel any previous in-flight tween before kicking
            // off a new one or doing a hard set.
            skyAbortPan();

            if (typeof fovDeg === 'number' && fovDeg > 0) {
                stel.core.fov = fovDeg * stel.D2R;
            }

            // Direct RA/Dec → altaz via spherical trig. Mirrors the
            // inverse of skyGetCenter — bypasses the minified-build's
            // unreliable stel.convertFrame so look-at actually lands
            // where we asked it to.
            var obs = stel.core.observer;
            var phi = obs.latitude;
            var mjd = obs.utc;
            var lng = obs.longitude;
            if (![phi, mjd, lng].every(function (v) {
                return typeof v === 'number' && isFinite(v);
            })) return false;

            // LST via Greenwich apparent sidereal time (same formula
            // as skyGetCenter, inverted direction).
            var T = mjd - 51544.5;
            var gstFrac = (T * 1.00273790935 + 0.7790572732640) % 1;
            if (gstFrac < 0) gstFrac += 1;
            var lst = 2 * Math.PI * gstFrac + lng;

            // Precess the ICRS/J2000 input to the equinox of date so it
            // matches the apparent-sidereal-time frame used below (and the
            // engine's own rendering). Without this the centre lands off
            // by the full J2000->now precession.
            var ofDate = precessRaDec(raDeg, decDeg, mjd, true);
            var raRad  = ofDate[0] * stel.D2R;
            var decRad = ofDate[1] * stel.D2R;
            var H = lst - raRad;
            var sinH = Math.sin(H), cosH = Math.cos(H);
            var sinDec = Math.sin(decRad), cosDec = Math.cos(decRad);
            var sinPhi = Math.sin(phi),    cosPhi = Math.cos(phi);

            var sinAlt = sinDec * sinPhi + cosDec * cosPhi * cosH;
            if (sinAlt >  1) sinAlt =  1;
            if (sinAlt < -1) sinAlt = -1;
            var alt = Math.asin(sinAlt);
            var cosAlt = Math.cos(alt);
            if (Math.abs(cosAlt) < 1e-12) cosAlt = 1e-12;

            var sinA = -sinH * cosDec / cosAlt;
            var cosA = (sinDec - sinAlt * sinPhi) / (cosAlt * cosPhi);
            var A = Math.atan2(sinA, cosA);

            // Normalise azimuth to [0, 2π).
            var TWO_PI = 2 * Math.PI;
            A = ((A % TWO_PI) + TWO_PI) % TWO_PI;

            // Set selection so the engine highlights the picked object
            // and the click handler can read it back. Setting selection
            // does NOT install a follow-lock, unlike pointAndLock —
            // exactly what we want here so the user's later drag
            // doesn't get pulled back to the target every frame.
            if (objHint) {
                try { stel.core.selection = objHint; } catch (_) { /* best effort */ }
            }

            // Smooth pan via a JS-side yaw/pitch tween rather than
            // stel.pointAndLock. pointAndLock sets core.target.lock
            // which navigation.c re-asserts on EVERY render frame
            // (line ~116-122 of src/navigation.c) — that's the
            // mechanism behind the "drag snaps back to selection"
            // bug. With direct yaw/pitch writes there's no lock and
            // no fight: the camera lands on the target and then the
            // user owns the view.
            //
            // ~700 ms with smoothstep easing matches the perceived
            // feel of the old pointAndLock animation closely enough.
            var startYaw = obs.yaw;
            var startPitch = obs.pitch;
            // Pick the shorter way around for azimuth wraparound.
            var dyaw = A - startYaw;
            if (dyaw >  Math.PI) dyaw -= TWO_PI;
            if (dyaw < -Math.PI) dyaw += TWO_PI;
            var dpitch = alt - startPitch;

            // If the move is tiny, skip the animation entirely.
            if (Math.abs(dyaw) < 1e-4 && Math.abs(dpitch) < 1e-4) {
                obs.yaw = A;
                obs.pitch = alt;
                return true;
            }

            var DURATION_MS = 700;
            var t0 = performance.now();
            var step = function (now) {
                var u = Math.min(1, (now - t0) / DURATION_MS);
                // smoothstep: 3u² − 2u³
                var s = u * u * (3 - 2 * u);
                var y = startYaw + dyaw * s;
                // Re-wrap yaw into [0, 2π) on write so the engine's
                // own bookkeeping doesn't get a negative or > 2π.
                y = ((y % TWO_PI) + TWO_PI) % TWO_PI;
                obs.yaw = y;
                obs.pitch = startPitch + dpitch * s;
                if (u < 1) {
                    __panRAF = requestAnimationFrame(step);
                } else {
                    __panRAF = 0;
                }
            };
            __panRAF = requestAnimationFrame(step);
            return true;
        } catch (e) {
            console.warn('[Sky] skyLookAt failed:', e);
            return false;
        }
    }

    // Read the current centre of the map back as RA/Dec ICRS + fov.
    // Uses observer.yaw/pitch (altaz) → OBSERVED → CIRS → ICRF.
    // Compute view-centre RA/Dec from observer altaz + LST via direct
    // spherical trig. Avoids the engine's convertFrame chain which is
    // intermittently flaky in this minified build (silently returns
    // null/NaN). All inputs are direct numeric attributes on the
    // observer — same source the parallactic-angle calc already uses.
    //
    //   sin(δ) = sin(alt)·sin(φ) + cos(alt)·cos(φ)·cos(A_north)
    //   sin(H) = −sin(A_north)·cos(alt) / cos(δ)
    //   cos(H) = (sin(alt) − sin(δ)·sin(φ)) / (cos(δ)·cos(φ))
    //   RA   = LST − H
    //
    // where A_north is azimuth measured from north going east. The
    // stellarium engine appears to use that same convention (yaw=0
    // points north). LST derived via Greenwich apparent sidereal time
    // from observer.utc (MJD) plus observer.longitude.
    function skyGetCenter() {
        if (!window.__stel) return null;
        var stel = window.__stel;
        try {
            var obs = stel.core.observer;
            var phi = obs.latitude;
            var A   = obs.yaw;
            var alt = obs.pitch;
            var mjd = obs.utc;
            var lng = obs.longitude;
            var fov = stel.core.fov;
            if (![phi, A, alt, mjd, lng, fov].every(function (v) {
                return typeof v === 'number' && isFinite(v);
            })) return null;

            var sinPhi = Math.sin(phi), cosPhi = Math.cos(phi);
            var sinAlt = Math.sin(alt), cosAlt = Math.cos(alt);
            var sinA   = Math.sin(A),   cosA   = Math.cos(A);

            var sinDec = sinAlt * sinPhi + cosAlt * cosPhi * cosA;
            // Clamp to safe domain for asin.
            if (sinDec >  1) sinDec =  1;
            if (sinDec < -1) sinDec = -1;
            var dec = Math.asin(sinDec);
            var cosDec = Math.cos(dec);
            if (Math.abs(cosDec) < 1e-12) cosDec = 1e-12;

            var sinH = -sinA * cosAlt / cosDec;
            var cosH = (sinAlt - sinDec * sinPhi) / (cosDec * cosPhi);
            var H = Math.atan2(sinH, cosH);

            // LST: Greenwich apparent sidereal time from MJD + longitude.
            //   gst (rad) = 2π · fracpart((mjd − 51544.5)·1.00273790935 + 0.7790572732640)
            var T = mjd - 51544.5;
            var gstFrac = (T * 1.00273790935 + 0.7790572732640) % 1;
            if (gstFrac < 0) gstFrac += 1;
            var gst = 2 * Math.PI * gstFrac;
            var lst = gst + lng;

            var raRad = lst - H;
            // Normalise RA to [0, 2π).
            raRad = ((raRad % (2 * Math.PI)) + 2 * Math.PI) % (2 * Math.PI);

            var raDateDeg = raRad / stel.D2R;
            var decDateDeg = dec  / stel.D2R;
            var fovDeg = fov   / stel.D2R;
            // The altaz math above yields equinox-of-date coordinates;
            // precess back to ICRS/J2000 so callers (skyTarget "Centre
            // ra,dec", drag-to-frame, map clicks) get the same frame the
            // catalogue + look-at use.
            var icrs = precessRaDec(raDateDeg, decDateDeg, mjd, false);
            var raDeg = icrs[0], decDeg = icrs[1];
            if (!isFinite(raDeg) || !isFinite(decDeg) || !isFinite(fovDeg)) {
                return null;
            }
            return { raDeg: raDeg, decDeg: decDeg, fovDeg: fovDeg };
        } catch (e) {
            console.warn('[Sky] skyGetCenter failed:', e);
            return null;
        }
    }

    // -----------------------------------------------------------------
    // SWE-5: FOV overlays. One shared layer holds two GeoJSON objects
    // (mount + target rectangles) plus an optional mosaic grid.
    // Re-created on each set-fov-overlays message because the engine's
    // geojson object doesn't seem to expose a stable mutate-data API —
    // remove old, add fresh. Cheap (≤ few polygons).
    // -----------------------------------------------------------------
    var __skyFovLayer = null;
    // RDPA-3: alignTarget / alignActual / alignLine slots are used by
    // the rudimentary polar alignment workflow. Target = where the
    // mount SHOULD be pointing (the catalog object the user picked),
    // actual = where it actually ended up (from plate solve). The line
    // between them visualises the pointing error as an angular vector.
    var __skyFovObjs = { mount: null, target: null, aux: null, guide: null,
                          horizon: null,
                          alignTarget: null, alignActual: null, alignLine: null };
    var __horizonPoints = [];   // [{ azimuth, altitude }] sorted by azimuth
    // Mosaic tiles are drawn ONE geojson object per panel (exactly like the
    // mount rectangle) — the engine geojson parser renders a single Polygon
    // per object, so packing every panel into one FeatureCollection silently
    // dropped all but the first. Held in an array so all can be removed.
    var __skyMosaicObjs = [];

    function skyRemoveMosaic() {
        if (__skyFovLayer) {
            __skyMosaicObjs.forEach(function (o) {
                try {
                    if (typeof __skyFovLayer.remove === 'function') {
                        __skyFovLayer.remove(o);
                    }
                } catch (e) { /* engine may not support remove — swallow */ }
            });
        }
        __skyMosaicObjs = [];
    }

    // Extra imaging cameras (retired aux): one celestial geojson rect per
    // enabled imager, each a distinct colour with a "Cam N" label, held in an
    // array so all can be removed (like the mosaic tiles).
    var __skyImagerObjs = [];
    var __lastImagerFovs = [];
    var __imagerColors = ['#f59e0b', '#a855f7', '#06b6d4', '#84cc16', '#f43f5e', '#ec4899'];

    function skyRemoveImagers() {
        if (__skyFovLayer) {
            __skyImagerObjs.forEach(function (o) {
                try { if (typeof __skyFovLayer.remove === 'function') __skyFovLayer.remove(o); }
                catch (e) { /* swallow */ }
            });
        }
        __skyImagerObjs = [];
    }

    // Rebuild the imager rects from the last received list (called on pan so
    // labels stay glued, mirroring the mount/target/aux rebuilds).
    function skyRebuildImagerGeoJson() {
        var stel = window.__stel;
        if (!stel || !__skyFovLayer) return;
        skyRemoveImagers();
        (__lastImagerFovs || []).forEach(function (im, i) {
            if (!im || !(im.widthDeg > 0)) return;
            if (typeof im.raDeg !== 'number' || !isFinite(im.raDeg)) return;
            if (typeof im.decDeg !== 'number' || !isFinite(im.decDeg)) return;
            try {
                var color = __imagerColors[i % __imagerColors.length];
                var label = (im.name || ('Cam ' + (i + 2))) + '  '
                    + im.widthDeg.toFixed(2) + 'x' + im.heightDeg.toFixed(2);
                var o = stel.createObj('geojson', { data: skyFovGeoJson(im, color, true, label) });
                __skyFovLayer.add(o);
                __skyImagerObjs.push(o);
            } catch (e) { console.warn('[Sky] imager geojson build failed:', e); }
        });
    }

    function skyUpdateImagerFovs(imagers) {
        __lastImagerFovs = Array.isArray(imagers) ? imagers : [];
        skyRebuildImagerGeoJson();
    }

    function skyEnsureFovLayer() {
        if (__skyFovLayer || !window.__stel) return __skyFovLayer;
        try {
            __skyFovLayer = window.__stel.createLayer({
                id: 'polaris-fov', z: 10, visible: true
            });
        } catch (e) {
            console.warn('[Sky] createLayer failed:', e);
        }
        return __skyFovLayer;
    }

    // Build a 4-corner rectangle on the celestial sphere from
    // (centreRA, centreDec, widthDeg, heightDeg, rotationDeg).
    // Tangent-plane approximation is sufficient for camera-scale FOVs
    // (< 10°). Returns 5 [ra, dec] pairs (closed polygon — first ==
    // last per the GeoJSON spec).
    function skyFovRect(raDeg, decDeg, wDeg, hDeg, rotDeg, segments, flipV, axes) {
        // True sensor footprint via INVERSE GNOMONIC (tangent-plane)
        // projection. The old code did ra = ra0 + x/cos(dec0) for every
        // corner, applying the centre's cos(dec) to the whole box -- which
        // skews wide fields (and any field far from the equator, like
        // dec -53°) into a parallelogram. Projecting each corner properly
        // gives the real rectangle the camera sees. Edges are sampled at
        // `segments` points so the slight on-sky curvature of a large FOV
        // renders smoothly instead of as straight chords.
        //
        // Orientation comes from ONE of two sources:
        //   - `axes` (preferred): unit sky-direction vectors of the sensor's
        //     +x and +y axes, derived from the plate solve's CD matrix. Exact
        //     — carries PARITY (mirror), which a scalar angle cannot. This is
        //     what fixed the SV605CC field report of mount/camera FOVs drawn
        //     mirrored / 180° off.
        //   - `rotDeg` (fallback, no solve/CD): tangent-plane rotation as
        //     before.
        segments = segments || 1;
        var rot = (rotDeg || 0) * Math.PI / 180;
        var cosR = Math.cos(rot), sinR = Math.sin(rot);
        var hw = wDeg / 2, hh = hDeg / 2;
        // Tangent-plane corners in DISPLAY coords (degrees): +x = sensor
        // right as shown on the client canvas, +y = sensor up on canvas.
        var corners = [
            [-hw, -hh], [+hw, -hh], [+hw, +hh], [-hw, +hh]
        ];
        var D2R = Math.PI / 180;
        var ra0 = raDeg * D2R, dec0 = decDeg * D2R;
        var sinD0 = Math.sin(dec0), cosD0 = Math.cos(dec0);

        function project(lx, ly) {
            // verticalFlipImage rig quirk: the captured frame is shown
            // mirrored top-for-bottom on the client, but the solve geometry
            // is in raw-frame coords. Mirror the sensor's vertical axis so
            // the drawn rectangle (footprint + label edge + crosshair)
            // matches what the operator sees instead of being upside down.
            if (flipV) ly = -ly;
            var xi, eta;
            if (axes) {
                // Canvas row 0 renders at the TOP; the FITS handed to the
                // solver declares its first row per the FITS convention
                // (+y up), so the solver's frame is the VERTICAL MIRROR of
                // what the operator sees. Map display-up to FITS -y here,
                // then through the CD-derived axes. This replaces the old
                // "+180°" fudge, which rotated instead of mirroring and
                // left a horizontal mirror behind.
                var fy = -ly;
                xi  = (lx * axes.xE + fy * axes.yE) * D2R;   // East (RA)
                eta = (lx * axes.xN + fy * axes.yN) * D2R;   // North (Dec)
            } else {
                // rotate in the tangent plane, then to radians standard coords
                xi  = (lx * cosR - ly * sinR) * D2R;   // East (RA)
                eta = (lx * sinR + ly * cosR) * D2R;   // North (Dec)
            }
            var rho = Math.sqrt(xi * xi + eta * eta);
            if (rho < 1e-12) return [raDeg, decDeg];
            var c = Math.atan(rho);
            var sinc = Math.sin(c), cosc = Math.cos(c);
            var dec = Math.asin(cosc * sinD0 + eta * sinc * cosD0 / rho);
            var ra = ra0 + Math.atan2(xi * sinc,
                                      rho * cosD0 * cosc - eta * sinD0 * sinc);
            return [ra / D2R, dec / D2R];
        }

        var ring = [];
        for (var i = 0; i < corners.length; i++) {
            var a = corners[i], b = corners[(i + 1) % corners.length];
            for (var s = 0; s < segments; s++) {
                var t = s / segments;
                ring.push(project(a[0] + (b[0] - a[0]) * t,
                                  a[1] + (b[1] - a[1]) * t));
            }
        }
        ring.push(ring[0].slice()); // close
        return ring;
    }

    // Unit sky-direction vectors of the sensor axes from the solve's CD
    // matrix. FITS WCS: (xi, eta) = CD · (dx, dy) with axis 1 = RA-like
    // (East-positive) and axis 2 = Dec-like (North-positive), so column 1
    // = sky direction of image +x and column 2 = image +y — parity and
    // all. Returns null when the matrix is missing/degenerate.
    function skyAxesFromCd(cd) {
        if (!cd) return null;
        var c11 = +cd.cd11, c12 = +cd.cd12, c21 = +cd.cd21, c22 = +cd.cd22;
        if (!isFinite(c11) || !isFinite(c12) || !isFinite(c21) || !isFinite(c22))
            return null;
        var xLen = Math.sqrt(c11 * c11 + c21 * c21);
        var yLen = Math.sqrt(c12 * c12 + c22 * c22);
        if (!(xLen > 0) || !(yLen > 0)) return null;
        return {
            xE: c11 / xLen, xN: c21 / xLen,
            yE: c12 / yLen, yN: c22 / yLen
        };
    }

    function skyFovGeoJson(centre, color, glow, labelOverride) {
        var raDeg = centre.raDeg, decDeg = centre.decDeg;
        var w = centre.widthDeg, h = centre.heightDeg;
        // Preferred orientation source: the CD matrix from the plate solve
        // (exact, parity included — see skyAxesFromCd/skyFovRect). Fallback
        // when no solve has run: the scalar rotation with the legacy +180°
        // convention fudge (the position angle convention used upstream is
        // opposite to how the rectangle rotation is applied here). The CD
        // path supersedes the fudge entirely.
        var axes = skyAxesFromCd(centre.cd);
        var rot = (centre.rotationDeg || 0) + 180;
        var flipV = !!centre.flipV;
        // Sample each edge so a wide FOV's on-sky curvature renders smooth
        // (16 pts/edge); the crosshair lines below stay at 1 (just ends).
        var ring = skyFovRect(raDeg, decDeg, w, h, rot, 16, flipV, axes);
        // Engine geojson parser only knows: stroke, fill, stroke-width,
        // stroke-opacity, fill-opacity, stroke-glow. Plus title +
        // text-anchor + text-offset on Point features.
        var props = {
            stroke: color,
            'stroke-width': 2,
            'stroke-opacity': 1,
            'stroke-glow': true,
            fill: color,
            'fill-opacity': 0.0
        };
        // Crosshair: two LineString features through the centre, edge
        // midpoint to edge midpoint, matching the rotation of the
        // rectangle. Built with the same tangent-plane helper so the
        // dec scaling stays consistent with the perimeter ring.
        var crossH = skyFovRect(raDeg, decDeg, w, 0, rot, 1, flipV, axes);
        var crossV = skyFovRect(raDeg, decDeg, 0, h, rot, 1, flipV, axes);
        var hLine = [crossH[0], crossH[1]];
        var vLine = [crossV[0], crossV[1]];
        var crossProps = {
            stroke: color,
            'stroke-width': 1,
            'stroke-opacity': 0.35,
            'stroke-glow': false
        };
        // Single combined label along the TOP edge of the rectangle.
        // text-rotate must compose the camera rotation (rot) with the
        // PROJECTION rotation induced by alt-az → screen — i.e. the
        // parallactic angle at the rectangle's centre. Without the
        // parallactic component the label stays screen-horizontal
        // even when the engine projects the rectangle at a tilt
        // (which is what the user noticed: "só o label do FOV da
        // montagem que não gira").
        // Engine geojson title is rendered via paint_text → NanoVG,
        // which in the upstream simple-html demo wraps long strings at
        // the first space when no font is explicitly loaded (we don't
        // call stel.setFont). Confirmed in user testing: a long
        // "Scope  W° × H°  Rotation X°" came out as "Scope" + "4.01"
        // stacked vertically. Use a single hyphen-joined token with
        // NO inner whitespace so the renderer can't wrap.
        // When the CD axes drove the geometry, derive the label angle from
        // them too (the scalar `rot` may not match the drawn rectangle):
        // display-up (lx=0, ly=+1) maps through fy=-1 to sky direction
        // (-yE, -yN); its PA east-of-north is atan2(-yE, -yN), and the
        // fallback geometry satisfies PA_up = -rot, so rot = -PA_up.
        if (axes) {
            rot = -Math.atan2(-axes.yE, -axes.yN) * 180 / Math.PI;
        }
        // `rot` carries the geometry's +180° convention (both paths), which
        // a rectangle does not show but its label does: the text came out
        // upside down and read 180° away from the target label for the same
        // camera. The label uses the camera angle itself, as the red one does.
        var labelRot = rot - 180;
        var rotPositive = ((labelRot % 360) + 360) % 360;
        var labelText = (labelOverride != null && labelOverride !== '')
            ? labelOverride
            : 'Scope ' + w.toFixed(2) + 'x' + h.toFixed(2)
              + ' rot ' + rotPositive.toFixed(1);
        var midTop = [(ring[2][0] + ring[3][0]) / 2, (ring[2][1] + ring[3][1]) / 2];
        var parallactic = skyParallacticAt(raDeg, decDeg);
        // The engine parses text-rotate as `-degrees * DD2R`
        // (geojson_parser.c line 402) → positive input rotates the
        // text counter-clockwise on screen. CSS `rotate(Xdeg)` is
        // clockwise. Negate here so the mount label tilts in the
        // SAME visible direction as the rectangle (and as the CSS-
        // rotated target label). Live-rebuild from the change hook
        // (see skyRebuildMountGeoJson) keeps the text-rotate fresh
        // as time advances and parallactic at the rect evolves.
        var textRotate = -(labelRot + parallactic);
        var labelProps = {
            stroke: color,
            'stroke-opacity': 1,
            'stroke-width': 0,
            fill: color,
            'fill-opacity': 0,
            title: labelText,
            'text-anchor': 'bottom',
            'text-offset': [0, -6],
            // Smaller than the engine's default (FONT_SIZE_BASE ≈ 14px)
            // so the mount label matches the CSS .fov-label sizing
            // (11px) and doesn't tower over the rectangle.
            'text-size': 11,
            'text-rotate': textRotate
        };
        return {
            type: 'FeatureCollection',
            features: [
                { type: 'Feature', properties: props,
                  geometry: { type: 'Polygon', coordinates: [ring] } },
                { type: 'Feature', properties: crossProps,
                  geometry: { type: 'LineString', coordinates: hLine } },
                { type: 'Feature', properties: crossProps,
                  geometry: { type: 'LineString', coordinates: vLine } },
                { type: 'Feature', properties: labelProps,
                  geometry: { type: 'Point', coordinates: midTop } }
            ]
        };
    }

    // SWE-5: target FOV as a screen-anchored CSS box (#sky-target-fov
    // in the iframe HTML). Sized by the ratio of camera FOV to the
    // engine's current core.fov, mapped to the canvas pixel dimensions.
    // Always at viewport centre — that's the whole point ("the planning
    // rectangle is wherever the user is looking right now").
    // Parallactic angle q (degrees) computed directly from observer
    // altaz + latitude — no convertFrame, no LST, no RA/Dec round-
    // trip needed. The engine's observer.yaw/pitch (altaz of the view
    // centre) is always populated and accessible without going through
    // SweObj string allocation.
    //
    // Formula from spherical trig:
    //   q = atan2( sin(A) · cos(φ),
    //              sin(φ) · cos(alt) − sin(alt) · cos(φ) · cos(A) )
    //
    // where:
    //   A   = observer.yaw   (azimuth, radians)
    //   alt = observer.pitch (altitude, radians)
    //   φ   = observer.latitude
    //
    // Sign convention depends on which way the engine measures
    // azimuth. We negate at the end if the box rotates the wrong way
    // — easy fix from console.
    // Parallactic angle at a specific RA/Dec (degrees). Same trig as
    // skyParallacticAngleDeg but with caller-supplied coords instead
    // of the view centre — used to align the mount rectangle's label
    // with how the engine renders the rectangle (projection-induced
    // rotation on the screen).
    //
    //   q = atan2( sin(H),  tan(φ)·cos(δ) − sin(δ)·cos(H) )
    //
    // where H = LST − RA, φ = observer latitude. LST derived from
    // observer.utc via Greenwich apparent sidereal time, same as
    // skyGetCenter / skyLookAt.
    function skyParallacticAt(raDeg, decDeg) {
        try {
            var stel = window.__stel;
            if (!stel || !stel.core || !stel.core.observer) return 0;
            var obs = stel.core.observer;
            var phi = obs.latitude;
            var mjd = obs.utc;
            var lng = obs.longitude;
            if (![phi, mjd, lng].every(function (v) {
                return typeof v === 'number' && isFinite(v);
            })) return 0;
            var T = mjd - 51544.5;
            var gstFrac = (T * 1.00273790935 + 0.7790572732640) % 1;
            if (gstFrac < 0) gstFrac += 1;
            var lst = 2 * Math.PI * gstFrac + lng;
            var raRad = raDeg * stel.D2R;
            var decRad = decDeg * stel.D2R;
            var H = lst - raRad;
            var sinH = Math.sin(H), cosH = Math.cos(H);
            var sinD = Math.sin(decRad), cosD = Math.cos(decRad);
            var q = Math.atan2(sinH, Math.tan(phi) * cosD - sinD * cosH);
            return q / stel.D2R;
        } catch (e) {
            return 0;
        }
    }

    function skyParallacticAngleDeg() {
        try {
            var stel = window.__stel;
            if (!stel || !stel.core || !stel.core.observer) return 0;
            var obs = stel.core.observer;
            var phi = obs.latitude;
            var A   = obs.yaw;
            var alt = obs.pitch;
            if (typeof phi !== 'number' || !isFinite(phi)) return 0;
            if (typeof A   !== 'number' || !isFinite(A))   return 0;
            if (typeof alt !== 'number' || !isFinite(alt)) return 0;
            var sinA = Math.sin(A), cosA = Math.cos(A);
            var sinPhi = Math.sin(phi), cosPhi = Math.cos(phi);
            var sinAlt = Math.sin(alt), cosAlt = Math.cos(alt);
            var q = Math.atan2(
                sinA * cosPhi,
                sinPhi * cosAlt - sinAlt * cosPhi * cosA
            );
            return q / stel.D2R;
        } catch (e) {
            console.warn('[Sky] parallactic angle calc failed:', e);
            return 0;
        }
    }

    // Put a screen-anchored box on the centre of the CANVAS, which is the
    // centre of the engine's projection and the point zoom keeps fixed.
    // CSS left/top 50% centre it on the page instead, and the page is not
    // always the canvas: skyApplyViewport sizes the canvas from what the
    // parent reports, and in the Android app that was 64 px shorter than
    // the frame (the area above the bottom toolbar). The box then sat 32 px
    // below the projection centre, and the sky inside it slid away as the
    // operator zoomed out.
    function skyCentreOnCanvas(el, canvas) {
        if (!el || !canvas) return;
        var r = canvas.getBoundingClientRect();
        if (!(r.width > 0) || !(r.height > 0)) return;
        el.style.left = (r.left + window.scrollX + r.width / 2) + 'px';
        el.style.top = (r.top + window.scrollY + r.height / 2) + 'px';
    }

    function skyUpdateTargetFovBox(target) {
        __lastTargetFov = target || null;
        var el = document.getElementById('sky-target-fov');
        // Celestial-anchored red target: when the parent supplies a
        // raDeg/decDeg (set after a plate solve during imaging), the
        // red rectangle is drawn as an engine geojson glued to the
        // solved sky position — exactly like the blue mount rect — so
        // it "syncs to blue" at each solve and then visibly drifts
        // apart from the live mount rect between solves. When no
        // celestial anchor is given we fall back to the legacy
        // screen-anchored CSS box (used for drag-to-frame in SKY).
        var celestial = !!(target && target.widthDeg > 0
            && typeof target.raDeg === 'number' && isFinite(target.raDeg)
            && typeof target.decDeg === 'number' && isFinite(target.decDeg));
        if (celestial) {
            if (el) el.style.display = 'none';   // hide the CSS box
            skyRebuildTargetGeoJson();
            return;
        }
        // Not celestial — drop any geojson target left over from a
        // previous solve so we don't show two red rectangles.
        skyRemoveObj('target');
        if (!el) return;
        if (!target || !(target.widthDeg > 0)) {
            el.style.display = 'none';
            return;
        }
        var canvas = document.getElementById('stel-canvas');
        if (!canvas) { el.style.display = 'none'; return; }
        var viewW = canvas.clientWidth || canvas.width;
        var viewH = canvas.clientHeight || canvas.height;
        var engineFovDeg = 60; // safe default if read fails
        try {
            if (window.__stel && window.__stel.core
                && typeof window.__stel.core.fov === 'number'
                && isFinite(window.__stel.core.fov)) {
                engineFovDeg = window.__stel.core.fov / window.__stel.D2R;
            }
        } catch (e) { /* fall through to default */ }
        if (engineFovDeg <= 0) engineFovDeg = 60;
        // Engine fov is the viewport's *narrower* dimension worth of
        // sky in degrees. Use the shorter screen edge as the reference
        // to get px-per-deg, then size the box from camera FOV.
        var refPx = Math.min(viewW, viewH);
        var pxPerDeg = refPx / engineFovDeg;
        var wPx = target.widthDeg * pxPerDeg;
        var hPx = target.heightDeg * pxPerDeg;
        // SWE-5: rotation has two sources composed together:
        //   1. The CAMERA's roll angle from the plate solve / rotator
        //      (target.rotationDeg from the parent — usually 0 when no
        //      rotator + no solve).
        //   2. The PARALLACTIC angle at the view centre — this is the
        //      angle between celestial north and the engine's "screen
        //      up" direction. Without it, the rectangle stays aligned
        //      with screen up but the surrounding sky rotates around it
        //      as the user drags. With it, the rectangle stays glued
        //      to the celestial frame the same way an equatorial-mount
        //      camera does.
        var cameraRollDeg = target.rotationDeg || 0;
        // Use the SAME parallactic basis as the blue (mount) rectangle:
        // skyParallacticAt(centre) — the hour-angle formula whose sign was
        // verified against how the engine projects the celestial-anchored
        // rectangle. The earlier alt-az skyParallacticAngleDeg() used a
        // different azimuth convention and came out mirrored relative to the
        // blue box, so the red camera rectangle looked flipped / not rotated
        // with the mount. Computing it at the view centre (where this
        // screen-anchored box sits) makes red and blue agree.
        var parallacticDeg = 0;
        var __c = skyGetCenter();
        if (__c) parallacticDeg = skyParallacticAt(__c.raDeg, __c.decDeg);
        var rotDeg = cameraRollDeg + parallacticDeg;
        el.style.width = wPx + 'px';
        el.style.height = hPx + 'px';
        skyCentreOnCanvas(el, canvas);
        // verticalFlipImage: mirror the rectangle top-for-bottom (scaleY
        // before rotate reverses the rotation sense too) so the red box
        // matches the vertically-flipped captured frame, like the blue box.
        var flipTf = target.flipV ? ' scaleY(-1)' : '';
        el.style.transform = 'translate(-50%, -50%)' + flipTf
            + ' rotate(' + rotDeg.toFixed(2) + 'deg)';
        el.style.display = 'block';

        // SWE-5: single combined label "Target — W°×H° — Rotation X°"
        // above the top edge. Rotation in [0, 360) to match ASIAIR /
        // N.I.N.A. solver convention: the camera's sky angle alone, the
        // same number the plate solve reports and the blue box shows.
        // The parallactic part only tilts the drawing on screen.
        var rotPositive = ((cameraRollDeg % 360) + 360) % 360;
        var label = document.getElementById('sky-target-label');
        if (label) label.textContent =
            'Target  ' + target.widthDeg.toFixed(2) + '° × '
            + target.heightDeg.toFixed(2) + '°  Rotation '
            + rotPositive.toFixed(1) + '°';

        console.log('[Sky] target FOV box: ' + wPx.toFixed(0) + '×' + hPx.toFixed(0)
            + 'px (engineFov=' + engineFovDeg.toFixed(2) + '°, cam='
            + target.widthDeg.toFixed(2) + '°, rot=' + rotDeg.toFixed(1)
            + '° = cam ' + cameraRollDeg.toFixed(1) + '° + parallactic ' + parallacticDeg.toFixed(1) + '°)');
    }

    function skyRemoveObj(slot) {
        var obj = __skyFovObjs[slot];
        if (!obj || !__skyFovLayer) return;
        try {
            if (typeof __skyFovLayer.remove === 'function') {
                __skyFovLayer.remove(obj);
            }
        } catch (e) { /* engine may not support remove — swallow */ }
        __skyFovObjs[slot] = null;
    }

    // Cache the most recently received mount overlay so the change
    // hook can rebuild the geojson with a fresh text-rotate when the
    // user pans (centre parallactic changes → label needs to be
    // re-rotated to stay glued to the rectangle's top edge).
    var __lastMountFov = null;

    function skyRebuildMountGeoJson() {
        var stel = window.__stel;
        if (!stel || !__skyFovLayer || !__lastMountFov) return;
        if (!(__lastMountFov.widthDeg > 0)) return;
        try {
            skyRemoveObj('mount');
            __skyFovObjs.mount = stel.createObj('geojson', {
                data: skyFovGeoJson(__lastMountFov, '#60a5fa', false)
            });
            __skyFovLayer.add(__skyFovObjs.mount);
        } catch (e) {
            console.warn('[Sky] mount geojson rebuild failed:', e);
        }
    }

    // Cache + rebuild for the aux-camera FOV rectangle (pink) when it is
    // celestial-anchored (aux plate solve, or the solved target anchor
    // while imaging); rebuilt on pan so its label stays glued to the top
    // edge. The screen-anchored concentric-with-target case is a CSS box
    // instead — see skyUpdateAuxFovBox.
    var __lastAuxFov = null;

    function skyRebuildAuxGeoJson() {
        var stel = window.__stel;
        if (!stel || !__skyFovLayer || !__lastAuxFov) return;
        if (!(__lastAuxFov.widthDeg > 0)) return;
        try {
            skyRemoveObj('aux');
            __skyFovObjs.aux = stel.createObj('geojson', {
                data: skyFovGeoJson(__lastAuxFov, '#ec4899', true,
                    'Aux ' + __lastAuxFov.widthDeg.toFixed(2) + 'x'
                        + __lastAuxFov.heightDeg.toFixed(2))   // pink, glow
            });
            __skyFovLayer.add(__skyFovObjs.aux);
        } catch (e) {
            console.warn('[Sky] aux geojson rebuild failed:', e);
        }
    }

    // OAG guide-camera FOV rectangle (green). Always celestial-anchored: the
    // parent places it at the main-field centre plus the prism pick-off offset,
    // so it only exists with a raDeg/decDeg. Rebuilt on pan like the others so
    // its label stays glued to the top edge.
    var __lastGuideFov = null;

    function skyRebuildGuideGeoJson() {
        var stel = window.__stel;
        if (!stel || !__skyFovLayer || !__lastGuideFov) return;
        if (!(__lastGuideFov.widthDeg > 0)) return;
        if (typeof __lastGuideFov.raDeg !== 'number' || !isFinite(__lastGuideFov.raDeg)) return;
        try {
            skyRemoveObj('guide');
            __skyFovObjs.guide = stel.createObj('geojson', {
                data: skyFovGeoJson(__lastGuideFov, '#22c55e', true,
                    'OAG ' + __lastGuideFov.widthDeg.toFixed(2) + 'x'
                        + __lastGuideFov.heightDeg.toFixed(2))   // green, glow
            });
            __skyFovLayer.add(__skyFovObjs.guide);
        } catch (e) {
            console.warn('[Sky] guide geojson rebuild failed:', e);
        }
    }

    // Celestial-only: draw the green OAG rectangle when the parent supplies a
    // raDeg/decDeg (main-field centre + prism offset), else drop it.
    function skyUpdateGuideFov(guide) {
        __lastGuideFov = guide || null;
        var celestial = !!(guide && guide.widthDeg > 0
            && typeof guide.raDeg === 'number' && isFinite(guide.raDeg)
            && typeof guide.decDeg === 'number' && isFinite(guide.decDeg));
        if (celestial) {
            skyRebuildGuideGeoJson();
            console.log('[Sky] OAG guide FOV rect at RA=' + guide.raDeg.toFixed(2)
                + ' Dec=' + guide.decDeg.toFixed(2) + ' size=' + guide.widthDeg.toFixed(2)
                + 'x' + guide.heightDeg.toFixed(2));
        } else {
            skyRemoveObj('guide');
        }
    }

    // Rebuild the celestial-anchored red target rectangle from the
    // last received target overlay. Mirrors skyRebuildMountGeoJson so
    // a pan (centre parallactic changes) keeps the label glued to the
    // rectangle. No-op unless the last target carried a raDeg/decDeg.
    function skyRebuildTargetGeoJson() {
        var stel = window.__stel;
        if (!stel || !__skyFovLayer || !__lastTargetFov) return;
        var t = __lastTargetFov;
        if (!(t.widthDeg > 0)) return;
        if (typeof t.raDeg !== 'number' || !isFinite(t.raDeg)) return;
        if (typeof t.decDeg !== 'number' || !isFinite(t.decDeg)) return;
        try {
            skyRemoveObj('target');
            __skyFovObjs.target = stel.createObj('geojson', {
                data: skyFovGeoJson(t, '#dc2626', true)   // red, glow
            });
            __skyFovLayer.add(__skyFovObjs.target);
        } catch (e) {
            console.warn('[Sky] target geojson rebuild failed:', e);
        }
    }

    // Aux-camera FOV, same dual mechanics as the red target: celestial-
    // anchored geojson when the parent supplies a raDeg/decDeg (the aux's
    // own plate solve, or the solved target anchor while imaging), else a
    // screen-anchored pink CSS box (#sky-aux-fov) CONCENTRIC with the red
    // drag-to-frame box — main and aux ride the same mount, so until an
    // aux solve says otherwise they're assumed co-pointed.
    function skyUpdateAuxFovBox(aux) {
        __lastAuxFov = aux || null;
        var el = document.getElementById('sky-aux-fov');
        var celestial = !!(aux && aux.widthDeg > 0
            && typeof aux.raDeg === 'number' && isFinite(aux.raDeg)
            && typeof aux.decDeg === 'number' && isFinite(aux.decDeg));
        if (celestial) {
            if (el) el.style.display = 'none';
            skyRebuildAuxGeoJson();
            console.log('[Sky] aux FOV rect created at RA=' + aux.raDeg.toFixed(2)
                + '° Dec=' + aux.decDeg.toFixed(2) + '° size=' + aux.widthDeg.toFixed(2)
                + '°×' + aux.heightDeg.toFixed(2) + '°');
            return;
        }
        // Not celestial — drop any geojson aux left over from a solve.
        skyRemoveObj('aux');
        if (!el) return;
        if (!aux || !(aux.widthDeg > 0)) {
            el.style.display = 'none';
            return;
        }
        var canvas = document.getElementById('stel-canvas');
        if (!canvas) { el.style.display = 'none'; return; }
        var viewW = canvas.clientWidth || canvas.width;
        var viewH = canvas.clientHeight || canvas.height;
        var engineFovDeg = 60;
        try {
            if (window.__stel && window.__stel.core
                && typeof window.__stel.core.fov === 'number'
                && isFinite(window.__stel.core.fov)) {
                engineFovDeg = window.__stel.core.fov / window.__stel.D2R;
            }
        } catch (e) { /* fall through to default */ }
        if (engineFovDeg <= 0) engineFovDeg = 60;
        var refPx = Math.min(viewW, viewH);
        var pxPerDeg = refPx / engineFovDeg;
        // Same rotation composition as the target box: camera roll +
        // parallactic at the view centre, so pink and red rotate together.
        var cameraRollDeg = aux.rotationDeg || 0;
        var parallacticDeg = 0;
        var __c = skyGetCenter();
        if (__c) parallacticDeg = skyParallacticAt(__c.raDeg, __c.decDeg);
        var rotDeg = cameraRollDeg + parallacticDeg;
        el.style.width = (aux.widthDeg * pxPerDeg) + 'px';
        el.style.height = (aux.heightDeg * pxPerDeg) + 'px';
        skyCentreOnCanvas(el, document.getElementById('stel-canvas'));
        var flipTf = aux.flipV ? ' scaleY(-1)' : '';
        el.style.transform = 'translate(-50%, -50%)' + flipTf
            + ' rotate(' + rotDeg.toFixed(2) + 'deg)';
        el.style.display = 'block';
        var label = document.getElementById('sky-aux-label');
        if (label) label.textContent =
            'Aux  ' + aux.widthDeg.toFixed(2) + '° × '
            + aux.heightDeg.toFixed(2) + '°';
    }

    // ---- Custom horizon overlay -----------------------------------------
    // A ground-fixed az→alt skyline. The engine works in alt/az via
    // observer.yaw/pitch, but geojson objects are RA/Dec, so we convert the
    // horizon to RA/Dec OF DATE (same sidereal basis as skyLookAt) and rebuild
    // it on pan/time so it stays glued to the ground. FIELD-VERIFY: the frame
    // conversion (of-date vs J2000) mirrors skyLookAt's inverse but hasn't been
    // checked against a live sky — confirm the skyline sits on the real horizon.
    function horizonAltAt(az) {
        var pts = __horizonPoints;
        if (!pts.length) return 0;
        if (pts.length === 1) return pts[0].altitude;
        az = ((az % 360) + 360) % 360;
        var lo = pts[pts.length - 1], hi = pts[0];
        for (var i = 0; i < pts.length; i++) {
            if (pts[i].azimuth <= az) lo = pts[i];
            if (pts[i].azimuth >= az) { hi = pts[i]; break; }
        }
        var span = hi.azimuth - lo.azimuth; if (span <= 0) span += 360;
        if (span <= 1e-9) return hi.altitude;
        var pos = az - lo.azimuth; if (pos < 0) pos += 360;
        var f = Math.max(0, Math.min(1, pos / span));
        return lo.altitude + f * (hi.altitude - lo.altitude);
    }

    function azAltToRaDec(azDeg, altDeg) {
        var stel = window.__stel;
        if (!stel || !stel.core || !stel.core.observer) return null;
        var obs = stel.core.observer, D2R = stel.D2R;
        var phi = obs.latitude, mjd = obs.utc, lng = obs.longitude;
        if (![phi, mjd, lng].every(function (v) { return typeof v === 'number' && isFinite(v); })) return null;
        var T = mjd - 51544.5;
        var gstFrac = (T * 1.00273790935 + 0.7790572732640) % 1;
        if (gstFrac < 0) gstFrac += 1;
        var lst = 2 * Math.PI * gstFrac + lng;
        var A = azDeg * D2R, alt = altDeg * D2R;
        var sinAlt = Math.sin(alt), cosAlt = Math.cos(alt);
        var sinPhi = Math.sin(phi), cosPhi = Math.cos(phi);
        var sinDec = sinAlt * sinPhi + cosAlt * cosPhi * Math.cos(A);
        if (sinDec > 1) sinDec = 1; if (sinDec < -1) sinDec = -1;
        var dec = Math.asin(sinDec);
        var cosDec = Math.cos(dec); if (Math.abs(cosDec) < 1e-12) cosDec = 1e-12;
        var sinH = -Math.sin(A) * cosAlt / cosDec;
        var cosH = (sinAlt - sinDec * sinPhi) / (cosDec * cosPhi);
        var H = Math.atan2(sinH, cosH);
        var TWO_PI = 2 * Math.PI;
        var ra = ((lst - H) % TWO_PI + TWO_PI) % TWO_PI;
        return [ra / D2R, dec / D2R];
    }

    // Site landscape (issue #80): the user's own panorama, converted on the
    // host into a HiPS landscape and served at
    // /api/sky/landscape/hips/{version}/. The engine keeps every landscape it
    // was given and draws the one in current_id, so Guéreins stays registered
    // and comes back when the site one is removed. The properties file is
    // probed first: if it doesn't load (removed, or the login cookie is
    // missing), Guéreins stays on instead of an empty ground.
    function apiBaseUrl() {
        return skyBaseUrl().replace(/sky\/$/, '');
    }
    function skyApplySiteLandscape(info) {
        var lss = window.__stel && window.__stel.core && window.__stel.core.landscapes;
        if (!lss) return;
        if (!info || !info.version) {
            try { lss.current_id = 'guereins'; } catch (e) { /* engine without landscapes */ }
            return;
        }
        var base = apiBaseUrl() + 'api/sky/landscape/hips/' + info.version;
        var key = 'site-' + info.version;
        fetch(base + '/properties', { credentials: 'same-origin', cache: 'no-store' })
            .then(function (r) {
                if (!r.ok) throw new Error('HTTP ' + r.status);
                lss.addDataSource({ url: base, key: key });
                lss.current_id = key;
                console.log('[Sky] site landscape on: ' + (info.name || key));
            })
            .catch(function (e) {
                console.warn('[Sky] site landscape unavailable, keeping Guéreins:', e);
                try { lss.current_id = 'guereins'; } catch (e2) { /* ignore */ }
            });
    }
    function skyLoadSiteLandscape() {
        fetch(apiBaseUrl() + 'api/sky/landscape', { credentials: 'same-origin', cache: 'no-store' })
            .then(function (r) { return r.ok ? r.json() : null; })
            .then(function (j) { if (j && j.landscape) skyApplySiteLandscape(j.landscape); })
            .catch(function (e) { console.warn('[Sky] could not ask for a site landscape:', e); });
    }

    function skySetHorizon(points) {
        __horizonPoints = (points || []).map(function (p) {
            return { azimuth: ((+p.azimuth % 360) + 360) % 360, altitude: +p.altitude };
        }).sort(function (a, b) { return a.azimuth - b.azimuth; });
        skyRebuildHorizon();
    }

    function skyRebuildHorizon() {
        var stel = window.__stel;
        skyRemoveObj('horizon');
        if (!stel || !__skyFovLayer || __horizonPoints.length < 2) return;
        try {
            var coords = [];
            for (var az = 0; az <= 360; az += 3) {
                var rd = azAltToRaDec(az, horizonAltAt(az));
                if (rd) coords.push(rd);
            }
            if (coords.length < 2) return;
            __skyFovObjs.horizon = stel.createObj('geojson', {
                data: { type: 'FeatureCollection', features: [{
                    type: 'Feature',
                    properties: { stroke: '#ef4444', 'stroke-width': 2,
                                  'stroke-opacity': 0.85, 'stroke-glow': true },
                    geometry: { type: 'LineString', coordinates: coords } }] }
            });
            __skyFovLayer.add(__skyFovObjs.horizon);
        } catch (e) {
            console.warn('[Sky] horizon rebuild failed:', e);
        }
    }

    function skySetFovOverlays(mount, target, mosaic, aux, imagers, guide) {
        var stel = window.__stel;
        if (!stel) return;
        skyEnsureFovLayer();
        if (!__skyFovLayer) return;
        // Mount stays as a celestial-anchored geojson (engine renders
        // it where the scope is pointing, even if user drags away).
        // Mosaic likewise. Aux + target: dual — celestial geojson when
        // anchored to a solve, else SCREEN-anchored CSS boxes sized by
        // camera FOV ratio to engine fov, concentric at the viewport
        // centre (pink nested inside red).
        skyRemoveObj('mount');
        skyRemoveMosaic();
        __lastMountFov = mount || null;
        console.log('[Sky] set-fov-overlays mount=', mount, 'target=', target, 'aux=', aux);
        try {
            if (mount && mount.widthDeg > 0) {
                __skyFovObjs.mount = stel.createObj('geojson', {
                    data: skyFovGeoJson(mount, '#60a5fa', false)  // light blue
                });
                __skyFovLayer.add(__skyFovObjs.mount);
                console.log('[Sky] mount FOV rect created at RA=' + mount.raDeg.toFixed(2)
                    + '° Dec=' + mount.decDeg.toFixed(2) + '° size=' + mount.widthDeg.toFixed(2)
                    + '°×' + mount.heightDeg.toFixed(2) + '°');
            }
            // Aux camera FOV (pink): celestial geojson or CSS box.
            skyUpdateAuxFovBox(aux);
            // Extra imaging cameras (retired aux): a celestial rect each.
            skyUpdateImagerFovs(imagers);
            // OAG guide-camera FOV (green): celestial geojson only.
            skyUpdateGuideFov(guide);
            // Update the screen-anchored target FOV CSS box.
            skyUpdateTargetFovBox(target);
        } catch (e) {
            console.warn('[Sky] set-fov-overlays failed:', e);
        }

        // Mosaic grid in its OWN try so a failure here can't be masked by a
        // mount/target error above (and vice-versa). One geojson object per
        // panel via the exact mount-rectangle draw path (skyFovGeoJson), with
        // per-tile try + logging for diagnostics.
        if (mosaic && mosaic.tiles && mosaic.tiles.length) {
            console.log('[Sky] mosaic: building ' + mosaic.tiles.length
                + ' panels; first=', mosaic.tiles[0]);
            var made = 0;
            mosaic.tiles.forEach(function (t, i) {
                try {
                    if (!isFinite(t.raDeg) || !isFinite(t.decDeg)
                        || !(t.widthDeg > 0) || !(t.heightDeg > 0)) {
                        console.warn('[Sky] mosaic tile ' + i + ' has bad geometry', t);
                        return;
                    }
                    // cd (optional): a plate-solve CD matrix, so the panels
                    // take the camera's exact orientation like the mount box.
                    var obj = stel.createObj('geojson', {
                        data: skyFovGeoJson({
                            raDeg: t.raDeg, decDeg: t.decDeg,
                            widthDeg: t.widthDeg, heightDeg: t.heightDeg,
                            rotationDeg: t.rotationDeg || 0, flipV: false,
                            cd: t.cd || null
                        }, '#facc15', true, t.label ? ('Panel ' + t.label) : '')
                    });
                    __skyFovLayer.add(obj);
                    __skyMosaicObjs.push(obj);
                    made++;
                } catch (te) {
                    console.warn('[Sky] mosaic tile ' + i + ' create failed:', te, t);
                }
            });
            console.log('[Sky] mosaic grid created: ' + made + '/'
                + mosaic.tiles.length + ' panels');
        }
    }

    // -----------------------------------------------------------------
    // RDPA-3: alignment-marker overlay for the rudimentary polar
    // alignment workflow.
    //
    // Renders two coloured points (target green, actual red) and an
    // optional line between them. Same FOV layer as the FOV
    // rectangles; each marker lives in its own slot so re-running the
    // call just replaces the points without disturbing mount/target
    // FOV rects already on screen.
    //
    // Each `marker` arg is { raDeg, decDeg } or null. Passing null
    // clears that marker. The line is drawn iff both target AND
    // actual are non-null AND drawLine !== false.
    // -----------------------------------------------------------------
    function skySetAlignmentMarkers(target, actual, drawLine) {
        var stel = window.__stel;
        if (!stel) return;
        skyEnsureFovLayer();
        if (!__skyFovLayer) return;

        skyRemoveObj('alignTarget');
        skyRemoveObj('alignActual');
        skyRemoveObj('alignLine');

        try {
            if (target && typeof target.raDeg === 'number'
                       && typeof target.decDeg === 'number') {
                __skyFovObjs.alignTarget = stel.createObj('geojson', {
                    data: {
                        type: 'Feature',
                        properties: {
                            'marker-color': '#22c55e',  // bright green
                            'marker-size': 'medium',
                            stroke: '#22c55e', 'stroke-width': 2,
                            fill: '#22c55e', 'fill-opacity': 0.4
                        },
                        geometry: { type: 'Point', coordinates: [target.raDeg, target.decDeg] }
                    }
                });
                __skyFovLayer.add(__skyFovObjs.alignTarget);
            }
            if (actual && typeof actual.raDeg === 'number'
                       && typeof actual.decDeg === 'number') {
                __skyFovObjs.alignActual = stel.createObj('geojson', {
                    data: {
                        type: 'Feature',
                        properties: {
                            'marker-color': '#ef4444',  // bright red
                            'marker-size': 'medium',
                            stroke: '#ef4444', 'stroke-width': 2,
                            fill: '#ef4444', 'fill-opacity': 0.4
                        },
                        geometry: { type: 'Point', coordinates: [actual.raDeg, actual.decDeg] }
                    }
                });
                __skyFovLayer.add(__skyFovObjs.alignActual);
            }
            if (drawLine !== false && target && actual) {
                __skyFovObjs.alignLine = stel.createObj('geojson', {
                    data: {
                        type: 'Feature',
                        properties: {
                            stroke: '#f59e0b',  // amber for the error vector
                            'stroke-width': 2,
                            'stroke-opacity': 0.85
                        },
                        geometry: {
                            type: 'LineString',
                            coordinates: [
                                [target.raDeg, target.decDeg],
                                [actual.raDeg, actual.decDeg]
                            ]
                        }
                    }
                });
                __skyFovLayer.add(__skyFovObjs.alignLine);
            }
        } catch (e) {
            console.warn('[Sky] set-alignment-markers failed:', e);
        }
    }

    // -----------------------------------------------------------------
    // SWE-5: emit 'center' to the parent whenever the user drags the
    // sky (changes observer.yaw/pitch). The engine fires stel.change()
    // for any property update; we filter to observer pose changes and
    // throttle to ~10 Hz so the parent can keep its target FOV rect
    // anchored to the new map centre without flooding postMessage.
    // -----------------------------------------------------------------
    function skyInstallChangeHook() {
        var stel = window.__stel;
        if (!stel || typeof stel.change !== 'function') return;
        var lastEmit = 0;
        var lastFov = -1;
        var lastYaw = NaN, lastPitch = NaN;
        try {
            // Listen on every change; the engine emits a lot of these
            // (planets, atmosphere, etc.) so dedup ourselves by reading
            // the values we actually care about and bailing when they
            // haven't moved meaningfully. The minified build attr names
            // aren't always stable, so a broad filter is more reliable
            // than `if (attr === 'core.fov')`.
            stel.change(function (obj, attr) {
                var core = stel.core;
                if (!core) return;
                var fov = core.fov;
                var obs = core.observer;
                if (!obs) return;
                var yaw = obs.yaw, pitch = obs.pitch;
                var fovChanged = isFinite(fov) && fov !== lastFov;
                var poseChanged = (yaw !== lastYaw) || (pitch !== lastPitch);
                if (!fovChanged && !poseChanged) return;
                if (fovChanged) lastFov = fov;
                if (poseChanged) { lastYaw = yaw; lastPitch = pitch; }
                // Resize the SCREEN-anchored target box on any fov change
                // AND re-rotate it for the new parallactic angle on any
                // pose change. A celestial-anchored target (raDeg set) is
                // an engine geojson instead and is rebuilt below under the
                // 100ms throttle, so skip it here to avoid per-tick thrash.
                if (__lastTargetFov
                    && !(typeof __lastTargetFov.raDeg === 'number'
                         && isFinite(__lastTargetFov.raDeg))) {
                    skyUpdateTargetFovBox(__lastTargetFov);
                }
                // Screen-anchored pink aux box: same resize/re-rotate
                // treatment as the red target box it sits inside.
                if (__lastAuxFov
                    && !(typeof __lastAuxFov.raDeg === 'number'
                         && isFinite(__lastAuxFov.raDeg))) {
                    skyUpdateAuxFovBox(__lastAuxFov);
                }
                // The mount geojson's text-rotate depends on BOTH the
                // rectangle's parallactic angle AND the projection
                // centre's parallactic angle (see skyFovGeoJson). The
                // first is invariant under pan, the second isn't —
                // so rebuild the mount geojson on every pose change
                // to keep the label glued to the rect's top edge.
                // Throttled to the same 10 Hz as the parent 'center'
                // emit below so we don't thrash createObj/remove.
                var now = Date.now();
                if (now - lastEmit < 100) return;
                lastEmit = now;
                if (__lastMountFov) skyRebuildMountGeoJson();
                // Aux rides the same mount → rebuild it on pan too so its
                // pink label stays glued to the rectangle's top edge.
                if (__lastAuxFov && typeof __lastAuxFov.raDeg === 'number'
                    && isFinite(__lastAuxFov.raDeg)) {
                    skyRebuildAuxGeoJson();
                }
                // Extra imaging cameras: re-glue their labels on pan too.
                if (__lastImagerFovs && __lastImagerFovs.length) skyRebuildImagerGeoJson();
                // Same reasoning as the mount: a celestial-anchored red
                // target needs its label re-rotated for the new centre
                // parallactic on pan. Throttled with the mount rebuild.
                if (__lastTargetFov && typeof __lastTargetFov.raDeg === 'number'
                    && isFinite(__lastTargetFov.raDeg)) {
                    skyRebuildTargetGeoJson();
                }
                // OAG guide rect rides the same mount, so rebuild on pan too.
                if (__lastGuideFov && typeof __lastGuideFov.raDeg === 'number'
                    && isFinite(__lastGuideFov.raDeg)) {
                    skyRebuildGuideGeoJson();
                }
                // Custom horizon is ground-fixed → its RA/Dec projection shifts
                // as the view/time moves, so rebuild it alongside the others.
                if (__horizonPoints.length >= 2) skyRebuildHorizon();
                postToParent({
                    type: 'center',
                    center: skyGetCenter(),
                    fromDrag: true,
                    __from: 'sky-bridge'
                });
            });
        } catch (e) {
            console.warn('[Sky] change-hook install failed:', e);
        }
        // Window resize also requires re-measuring the target box —
        // canvas dimensions changed.
        window.addEventListener('resize', function () {
            if (__lastTargetFov) skyUpdateTargetFovBox(__lastTargetFov);
            if (__lastAuxFov) skyUpdateAuxFovBox(__lastAuxFov);
        });
    }

    // Cache the most recently received target so engine fov / window
    // resize callbacks can re-render the box without an extra
    // postMessage round-trip from the parent.
    var __lastTargetFov = null;

    // Size the document to what the parent measured on the frame element.
    //
    // iOS resolves `width=device-width` inside an iframe against the DEVICE
    // rather than the frame, so this document laid itself out narrower than
    // the frame it lives in and the strip on the right stayed unpainted
    // (white) in the iPhone app. The parent knows the real size; taking it
    // from there works whatever the platform does with the viewport meta.
    function skyApplyViewport(w, h) {
        if (!(w > 0) || !(h > 0)) return;
        var px = function (el) {
            if (!el) return;
            el.style.width = w + 'px';
            el.style.height = h + 'px';
        };
        px(document.documentElement);
        px(document.body);
        px(document.getElementById('stel-canvas'));
        // The engine reads the canvas box on resize; so does our own FOV
        // box re-measure handler above.
        try { window.dispatchEvent(new Event('resize')); } catch (e) { /* older WebKit */ }
    }

    // -----------------------------------------------------------------
    // Incoming message router (parent → iframe).
    // -----------------------------------------------------------------
    window.addEventListener('message', function (ev) {
        var msg = ev.data;
        if (!msg || typeof msg !== 'object' || !msg.type) return;
        if (msg.__from === 'sky-bridge') return;  // our own echo
        // Sizing is independent of the engine, so it must NOT wait in the
        // pre-ready queue: the parent sends it as soon as the tab opens.
        if (msg.type === 'set-viewport') {
            skyApplyViewport(msg.width, msg.height);
            return;
        }
        // Hold messages that arrive before the engine is ready. SWE-4
        // callers like Polaris's 30s sky ticker fire immediately on
        // page load and would otherwise no-op against a null __stel.
        if (!window.__stel) {
            (window.__skyPendingIn = window.__skyPendingIn || []).push(msg);
            return;
        }
        skyHandleMessage(msg);
    });

    // Diagnostic: read back the engine's view of the Sun in the OBSERVED
    // frame and log its altitude. Lets us tell at-a-glance whether
    // observer + time were applied correctly (sun above horizon at
    // night = engine bug, sun below horizon at day = engine bug, the
    // happy path matches local twilight tables).
    function skyLogSunDiag(tag) {
        try {
            var stel = window.__stel;
            if (!stel || !stel.core || !stel.core.observer) return;
            var sun = stel.getObj('Sun');
            if (!sun) return;
            var icrf = sun.getInfo('radec', stel.core.observer);
            // icrf is a 4-vector unit direction in the ICRF frame. Convert
            // to the OBSERVED frame (alt-az), z component is sin(altitude).
            var observed = stel.convertFrame(stel.core.observer,
                                              'ICRF', 'OBSERVED', icrf);
            if (!observed || observed.length < 3) return;
            var z = observed[2];
            var x = observed[0], y = observed[1];
            var horiz = Math.sqrt(x * x + y * y);
            var altDeg = Math.atan2(z, horiz) * 180 / Math.PI;
            var azDeg = (Math.atan2(y, x) * 180 / Math.PI + 360) % 360;
            var obs = stel.core.observer;
            var latDeg = obs.latitude * 180 / Math.PI;
            var lngDeg = obs.longitude * 180 / Math.PI;
            console.log('[Sky] sun diag ' + tag
                + ' | observer lat=' + latDeg.toFixed(2)
                + '° lng=' + lngDeg.toFixed(2)
                + '° utc(mjd)=' + obs.utc.toFixed(4)
                + ' | sun alt=' + altDeg.toFixed(1)
                + '° az=' + azDeg.toFixed(1) + '°');
        } catch (e) {
            console.warn('[Sky] sun diag failed:', e);
        }
    }

    function skyHandleMessage(msg) {
        var stel = window.__stel;
        switch (msg.type) {
            case 'set-render-paused':
                // Perf guard hook (see index.html inline script). Drops
                // the engine's rAF loop to a keep-alive rate while the
                // parent's SKY tab is hidden, on every client.
                if (typeof window.__skySetRenderIdle === 'function') {
                    window.__skySetRenderIdle(!!msg.paused);
                }
                break;
            case 'set-observer':
                if (typeof msg.lat === 'number') stel.core.observer.latitude = msg.lat * stel.D2R;
                if (typeof msg.lng === 'number') stel.core.observer.longitude = msg.lng * stel.D2R;
                if (typeof msg.elevation === 'number') stel.core.observer.elevation = msg.elevation;
                skyLogSunDiag('after set-observer');
                break;
            case 'set-time':
                if (typeof msg.utc === 'number') {
                    stel.core.observer.utc = stel.date2MJD(new Date(msg.utc));
                    skyLogSunDiag('after set-time');
                }
                break;
            case 'look-at':
                var obj = msg.objectName ? skyFindObject(msg.objectName) : null;
                skyLookAt(msg.raDeg, msg.decDeg, msg.fovDeg, obj);
                break;
            case 'search':
                var found = skyFindObject(msg.query);
                postToParent({
                    type: 'search-result',
                    query: msg.query,
                    result: found ? skyObjectInfo(found) : null,
                    __from: 'sky-bridge'
                });
                break;
            case 'get-center':
                postToParent({
                    type: 'center',
                    requestId: msg.requestId || null,
                    center: skyGetCenter(),
                    __from: 'sky-bridge'
                });
                break;
            case 'select-clear':
                try { stel.core.selection = 0; } catch (e) { /* swallow */ }
                break;
            case 'set-fov-overlays':
                // SWE-5: mount FOV (blue), target FOV (red dashed),
                // optional mosaic grid (yellow). Each side is null to
                // clear that overlay.
                skySetFovOverlays(msg.mount || null, msg.target || null, msg.mosaic || null, msg.aux || null, msg.imagers || null, msg.guide || null);
                break;
            case 'set-landscape':
                // Ground panorama and its fog on/off. The MOSAIC preview turns
                // them off so a target below the horizon still shows its stars.
                try {
                    var ls = stel.core && stel.core.landscapes;
                    if (ls) {
                        ls.visible = !!msg.visible;
                        if ('fog_visible' in ls) ls.fog_visible = !!msg.visible;
                    }
                } catch (e) { console.warn('[Sky] landscape toggle failed:', e); }
                break;
            case 'set-site-landscape':
                // After an import or a remove in SETTINGS: { landscape } or null.
                skyApplySiteLandscape(msg.landscape || null);
                break;
            case 'set-horizon':
                // Custom horizon (az→alt visibility mask). Drawn in the engine's
                // horizontal frame (converted to RA/Dec of date), rebuilt on pan.
                skySetHorizon(Array.isArray(msg.points) ? msg.points : []);
                break;
            case 'set-alignment-markers':
                // RDPA-3: target (green) + actual (red) point markers
                // + amber line for the rudimentary polar alignment
                // workflow. Each side null to clear that marker.
                // drawLine defaults to true; set false to only show
                // the two dots without the connecting segment.
                skySetAlignmentMarkers(msg.target || null, msg.actual || null,
                    msg.drawLine !== false);
                break;
            case 'set-grid':
                // Coordinate-grid toggle from the SKY toolbar. mode is one
                // of 'none' | 'altaz' | 'eq'. Drives the engine's azimuthal
                // (alt-az) and equatorial line layers; only one (or none)
                // is visible at a time. Property paths are the standard
                // stellarium-web-engine line module ids. Defensive: the
                // module set can vary by engine build, so guard each.
                try {
                    var lines = stel.core && stel.core.lines;
                    if (lines) {
                        var az = (msg.mode === 'altaz');
                        var eq = (msg.mode === 'eq');
                        if (lines.azimuthal) lines.azimuthal.visible = az;
                        if (lines.equatorial) lines.equatorial.visible = eq;
                        // Some builds expose the JNow equatorial grid under a
                        // separate id; keep it off so we don't double-draw.
                        if (lines.equatorial_jnow) lines.equatorial_jnow.visible = false;
                    }
                } catch (e) { console.warn('[Sky] grid toggle failed:', e); }
                break;
            case 'set-ecliptic':
                // Parent toggle for the ecliptic line (the plane of the solar
                // system, where the Sun/Moon/planets travel). Independent of
                // the coordinate grid above. Standard stellarium-web-engine
                // line-module id; guarded since the module set varies by build.
                try {
                    var ln = stel.core && stel.core.lines;
                    if (ln && ln.ecliptic) ln.ecliptic.visible = !!msg.visible;
                } catch (e) { console.warn('[Sky] ecliptic toggle failed:', e); }
                break;
            case 'set-satellites':
                // Parent toggle for artificial satellites (points + labels).
                try {
                    var sm = stel.core && stel.core.satellites;
                    if (sm) {
                        sm.visible = !!msg.visible;
                        sm.hints_visible = !!msg.visible;
                    }
                } catch (e) { console.warn('[Sky] satellites toggle failed:', e); }
                break;
            case 'set-dss-visible':
                // Parent toggle for the background imagery HiPS (DSS by
                // default). Turn off when offline (no network) or when the
                // user prefers the bare vector + bundled milkyway background.
                try {
                    if (stel.core && stel.core.dss)
                        stel.core.dss.visible = !!msg.visible;
                } catch (e) { console.warn('[Sky] DSS toggle failed:', e); }
                break;
            case 'set-sky-survey':
                // HiPS survey picker: point the background imagery slot at a
                // different full-sky survey (2MASS, Mellinger, unWISE, …).
                // remoteUrl is the CDS/alasky HiPS root; localUrl is the
                // optional offline bundle (only DSS ships one). Same slot as
                // the DSS default, so the user's framing is preserved.
                try {
                    swapSkySurvey(stel.core, msg.remoteUrl, msg.localUrl || null);
                } catch (e) { console.warn('[Sky] set-sky-survey failed:', e); }
                break;
            case 'set-constellations':
                // Parent toggle for constellation rendering. lines+labels
                // are the stick-figure overlay; art is the bundled western
                // illustration set (88 .webp). show_only_pointed is forced
                // off so the WHOLE sky shows constellations, not just the
                // one under the centre (the engine default is pointed-only).
                try {
                    var c = stel.core && stel.core.constellations;
                    if (c) {
                        c.show_only_pointed = false;
                        if (typeof msg.lines === 'boolean') {
                            c.lines_visible = msg.lines;
                            c.labels_visible = msg.lines;
                        }
                        if (typeof msg.art === 'boolean') c.images_visible = msg.art;
                    }
                } catch (e) { console.warn('[Sky] constellations toggle failed:', e); }
                break;
            default:
                console.log('[Sky] unknown message type:', msg.type);
        }
    }

    // Drain queued parent messages once the engine is ready.
    function skyDrainPending() {
        if (!window.__stel || !window.__skyPendingIn) return;
        var queue = window.__skyPendingIn;
        window.__skyPendingIn = [];
        for (var i = 0; i < queue.length; i++) {
            try { skyHandleMessage(queue[i]); }
            catch (e) { console.warn('[Sky] queued msg replay failed:', e); }
        }
    }

    // -----------------------------------------------------------------
    // Canvas click → map-click. Converts pixel coords to RA/Dec via
    // the engine's pick API if available, falling back to projecting
    // through observer altaz when not. Either path gives the parent
    // the celestial coordinate under the mouse so it can populate the
    // Slew & Center workflow.
    // -----------------------------------------------------------------
    // Extract a rich info object from an engine selection. Used by the
    // click handler to populate the info card on the left.
    function skyRichObjectInfo(obj) {
        if (!obj || !window.__stel) return null;
        var stel = window.__stel;
        var result = {};
        try {
            // Names: first cleaned designation as title, second as subtitle.
            if (typeof obj.designations === 'function') {
                var names = obj.designations() || [];
                result.names = names.slice(0, 6).map(function (n) {
                    return String(n).replace(/^NAME /, '');
                });
                result.name = result.names[0] || '';
                result.subtitle = result.names[1] || '';
            }
            // Types: first one is the most-specific (Sao, Gal, Neb, ...).
            try {
                if (typeof obj.getInfo === 'function') {
                    var types = obj.getInfo('TYPES');
                    if (Array.isArray(types)) result.types = types.slice(0, 3);
                }
            } catch (e) { /* not all objects have types */ }
            // Magnitude (apparent visual).
            try {
                if (typeof obj.getInfo === 'function') {
                    var vmag = obj.getInfo('VMAG');
                    if (typeof vmag === 'number' && isFinite(vmag)) {
                        result.magnitude = vmag;
                    }
                }
            } catch (e) {}
            // Distance.
            try {
                if (typeof obj.getInfo === 'function') {
                    var d = obj.getInfo('DISTANCE');  // metres
                    if (typeof d === 'number' && isFinite(d) && d > 0) {
                        result.distanceMeters = d;
                    }
                }
            } catch (e) {}
            // Radius (planetary objects, in metres).
            try {
                if (typeof obj.getInfo === 'function') {
                    var r = obj.getInfo('RADIUS');
                    if (typeof r === 'number' && isFinite(r) && r > 0) {
                        result.radiusMeters = r;
                    }
                }
            } catch (e) {}
            // RA/Dec ICRS J2000.
            var basic = skyObjectInfo(obj);
            if (basic) {
                result.raDeg = basic.raDeg;
                result.decDeg = basic.decDeg;
            }
        } catch (e) {
            console.warn('[Sky] skyRichObjectInfo failed:', e);
        }
        return result;
    }

    // Release pointAndLock as soon as the user drags the canvas, so the
    // engine doesn't keep snapping the map back to the previously picked
    // object. A small movement threshold avoids releasing on a stationary
    // click (the click handler below uses the engine's own selection
    // path, which should keep working without manual lock fiddling).
    (function installDragUnlock() {
        var canvas = document.getElementById('stel-canvas');
        if (!canvas) return;
        var downX = 0, downY = 0, tracking = false;
        var THRESHOLD_PX = 4;
        canvas.addEventListener('pointerdown', function (ev) {
            downX = ev.clientX; downY = ev.clientY; tracking = true;
        });
        canvas.addEventListener('pointermove', function (ev) {
            if (!tracking) return;
            var dx = ev.clientX - downX, dy = ev.clientY - downY;
            if (dx * dx + dy * dy < THRESHOLD_PX * THRESHOLD_PX) return;
            tracking = false;  // only release once per drag
            // Stop any in-flight bridge-side pan tween (e.g. user
            // grabbed the canvas mid-animation right after a search
            // or click). Without this the tween would keep writing
            // yaw/pitch over the user's drag deltas.
            skyAbortPan();
        });
        canvas.addEventListener('pointerup', function () { tracking = false; });
        canvas.addEventListener('pointercancel', function () { tracking = false; });
    })();

    // Zoom about the view centre while the red target box is screen-anchored.
    //
    // The engine zooms about the point under the cursor (wheel) or between
    // the fingers (pinch), which moves the view centre on every zoom. The
    // red drag-to-frame box is pinned to the view centre, so the sky inside
    // it changed as the operator zoomed: the box seemed to wander over the
    // sky. While that box is up, the wheel and the two-finger pinch are
    // taken over here and passed to the engine with the canvas centre as the
    // zoom point. A celestial-anchored red rectangle (while imaging) is an
    // engine geojson that zooms with the sky, so the engine's own behaviour
    // stays in that case.
    (function installCentredZoom() {
        var canvas = document.getElementById('stel-canvas');
        if (!canvas) return;

        function boxIsScreenAnchored() {
            var el = document.getElementById('sky-target-fov');
            return !!(el && el.style.display === 'block');
        }
        function engineReady() {
            var s = window.__stel;
            return !!(s && typeof s._core_on_zoom === 'function');
        }
        function zoomAtCentre(k) {
            var r = canvas.getBoundingClientRect();
            window.__stel._core_on_zoom(k, r.width / 2, r.height / 2);
        }

        // Wheel: the engine listens to the legacy 'mousewheel' (Chrome,
        // Safari) and 'DOMMouseScroll' (Firefox) events on the canvas. A
        // capture listener on window runs first and keeps the event from
        // reaching it. Same step as the engine: 1.05^(2 * notches).
        function onWheel(e) {
            if (e.target !== canvas || !boxIsScreenAnchored() || !engineReady()) return;
            var delta = e.type === 'DOMMouseScroll' ? -(e.detail || 0) : (e.wheelDelta || 0) / 120;
            e.preventDefault();
            e.stopPropagation();
            if (delta) zoomAtCentre(Math.pow(1.05, delta * 2));
        }
        window.addEventListener('mousewheel', onWheel, { capture: true, passive: false });
        window.addEventListener('DOMMouseScroll', onWheel, { capture: true, passive: false });

        // Pinch: once a second finger lands on the canvas, the gesture is
        // ours until every finger is up. The engine already saw the first
        // finger go down, so it is told that finger went up; otherwise it
        // would pan from a stale position when the gesture ends.
        var pinch = null;      // { d0, fov0 }
        var owned = false;     // gesture taken over, block until all fingers up
        function dist(t) {
            var dx = t[0].clientX - t[1].clientX, dy = t[0].clientY - t[1].clientY;
            return Math.sqrt(dx * dx + dy * dy);
        }
        function onTouchStart(e) {
            if (owned) { e.stopPropagation(); return; }
            if (e.target !== canvas || e.touches.length < 2) return;
            if (!boxIsScreenAnchored() || !engineReady()) return;
            var s = window.__stel, r = canvas.getBoundingClientRect();
            for (var i = 0; i < e.touches.length; i++) {
                var t = e.touches[i], isNew = false;
                for (var j = 0; j < e.changedTouches.length; j++) {
                    if (e.changedTouches[j].identifier === t.identifier) isNew = true;
                }
                if (!isNew && typeof s._core_on_mouse === 'function') {
                    try { s._core_on_mouse(t.identifier, 0, t.pageX - r.left, t.pageY - r.top, 1); }
                    catch (_) { /* engine ignores unknown touch ids */ }
                }
            }
            owned = true;
            pinch = { d0: dist(e.touches), fov0: s.core.fov };
            e.stopPropagation();
        }
        function onTouchMove(e) {
            if (!owned) return;
            e.preventDefault();
            e.stopPropagation();
            if (!pinch || e.touches.length < 2 || !(pinch.d0 > 0)) return;
            var s = window.__stel;
            var target = pinch.fov0 * pinch.d0 / dist(e.touches);
            if (isFinite(target) && target > 0) zoomAtCentre(s.core.fov / target);
        }
        function onTouchEnd(e) {
            if (!owned) return;
            e.stopPropagation();
            if (e.touches.length < 2) pinch = null;
            if (e.touches.length === 0) owned = false;
        }
        window.addEventListener('touchstart', onTouchStart, { capture: true, passive: true });
        window.addEventListener('touchmove', onTouchMove, { capture: true, passive: false });
        window.addEventListener('touchend', onTouchEnd, { capture: true, passive: true });
        window.addEventListener('touchcancel', onTouchEnd, { capture: true, passive: true });
    })();

    document.addEventListener('click', function (ev) {
        if (!window.__stel) return;
        var canvas = document.getElementById('stel-canvas');
        if (!canvas || ev.target !== canvas) return;
        var rect = canvas.getBoundingClientRect();
        var x = ev.clientX - rect.left;
        var y = ev.clientY - rect.top;
        var stel = window.__stel;
        try {
            // The engine handles clicks itself — it selects whatever is
            // under the cursor and sets stel.core.selection. Defer one
            // tick to read the new selection. If nothing got selected,
            // fall back to "click was in empty sky" and just emit coords.
            setTimeout(function () {
                try {
                    var sel = stel.core.selection;
                    if (sel) {
                        var rich = skyRichObjectInfo(sel);
                        if (rich && Number.isFinite(rich.raDeg)
                            && Number.isFinite(rich.decDeg)) {
                            postToParent({
                                type: 'map-click',
                                raDeg: rich.raDeg, decDeg: rich.decDeg,
                                objectName: rich.name || null,
                                object: rich,
                                __from: 'sky-bridge'
                            });
                            return;
                        }
                    }
                    // No selection — empty sky click. Return the
                    // engine's current map centre as a fallback.
                    var centre = skyGetCenter();
                    postToParent({
                        type: 'map-click',
                        raDeg: centre ? centre.raDeg : null,
                        decDeg: centre ? centre.decDeg : null,
                        objectName: null,
                        screenX: x, screenY: y,
                        __from: 'sky-bridge'
                    });
                } catch (selErr) {
                    console.warn('[Sky] selection read failed:', selErr);
                }
            }, 80);
        } catch (e) {
            console.warn('[Sky] click handler failed:', e);
        }
    });

    // -----------------------------------------------------------------
    // Init: detect WebGL, announce ready (or unavailable) to parent,
    // and update the on-screen status.
    //
    // Originally listened for window 'load', but Visual Studio's
    // BrowserLink injects long-lived SignalR connections
    // (/_vs/browserLink + negotiate?clientProtocol=2.1 + websocket
    // connect) that stay 'Pending' for the entire page lifetime in
    // dev mode. Some of those XHRs were holding the 'load' event back
    // and the bridge never reached its init — engine .js had loaded
    // (StelWebEngine on window) and engine WASM was cached, but
    // StelWebEngine({}) was never invoked, so onReady never fired,
    // __stel stayed undefined, and addDataSource was never called.
    // Console diagnostic confirmed: status panel still showed the
    // initial 'Loading sky engine…' HTML — setStatus(null) below
    // never ran.
    //
    // The canvas is in the DOM as soon as the parser passes <body>,
    // so DOMContentLoaded is enough. Run synchronously when the DOM
    // is already past 'loading' (covers the case where sky-bridge.js
    // gets cached and parses after DOMContentLoaded already fired).
    // -----------------------------------------------------------------
    function bootBridge() {
        var caps = detectWebGL();
        if (!caps.webgl2) {
            setStatus(
                caps.webgl
                    ? 'This browser has WebGL but no WebGL2 — the sky engine needs WebGL2. Try a recent Chrome / Firefox / Safari.'
                    : 'WebGL is not available — open Polaris from a desktop browser.');
            postToParent({ type: 'webgl-unavailable', webgl1: caps.webgl, __from: 'sky-bridge' });
            return;
        }

        // SWE-2: attempt to boot the WASM engine. The <script> tag
        // for js/wasm/stellarium-web-engine.js loads asynchronously
        // (with onerror logging a clear "build me" hint), so check
        // both whether it got injected AND whether StelWebEngine
        // arrived on the window.
        //
        // If the engine .js wasn't built yet (404), tell the parent
        // we're up but the engine is missing — the parent can show
        // a one-time toast asking the dev to run build-stellarium-web.sh
        // without breaking anything.
        if (typeof window.StelWebEngine !== 'function') {
            setStatus('Sky engine WASM not built yet — run scripts/build-stellarium-web.sh from the repo root.');
            postToParent({
                type: 'ready',
                version: BRIDGE_VERSION,
                webgl: true,
                webgl2: true,
                engineLoaded: false,
                engineMissing: true,
                __from: 'sky-bridge'
            });
            console.warn('[Sky] bridge ready v' + BRIDGE_VERSION + ' — engine missing');
            return;
        }

        // Engine .js is loaded. Boot it; it will fetch the .wasm
        // sidecar from the same directory. SWE-3 fills in the data
        // sources (stars / DSOs / surveys / etc.); for now the engine
        // initialises into an empty starfield, which is enough to
        // verify the WASM pipeline is alive.
        try {
            // Hide the loading-status panel as soon as we kick off
            // engine init — the engine starts drawing the atmosphere
            // + sun within a frame or two, and the placeholder text
            // would obscure that visual confirmation. onReady (below)
            // is a separate signal that the JS bridge can be called.
            setStatus(null);
            // wasmFile MUST be absolute. The engine .js is loaded from
            // /sky/js/wasm/stellarium-web-engine.js, and emscripten
            // resolves any relative wasmFile against that script's URL
            // — so 'js/wasm/stellarium-web-engine.wasm' becomes
            // /sky/js/wasm/js/wasm/stellarium-web-engine.wasm (path
            // duplicated) → silent 404 → onRuntimeInitialized never
            // fires → onReady never fires → __stel stays undefined.
            // Same emscripten-can't-do-relative-URLs trap that bit us
            // with addDataSource. skyBaseUrl() returns the absolute URL
            // of /sky/ so prepending it lands the wasm at the right
            // /sky/js/wasm/... path.
            // Persistent diagnostic hooks. emscripten swallows native
            // errors silently; without these, an asset-preload that
            // never resolves (runDependencies > 0 after preRun) leaves
            // the engine init pending forever with no observable error.
            // monitorRunDependencies fires on every addRunDependency /
            // removeRunDependency call, so a stuck >0 count surfaces
            // immediately in the console.
            // onReady extracted into a named function so we can call it
            // manually from the Module.ready.then() handler below if the
            // engine's "if (Module.onReady) Module.onReady(Module)" line
            // doesn't fire on its own (which is the case in this build —
            // Module.core gets set inside onRuntimeInitialized but the
            // onReady invocation that follows never reaches us).
            function onEngineReady(stel) {
                if (window.__stel) return;       // idempotent — engine may try twice
                window.__stel = stel;            // exposed for SWE-4 RPC handlers

                // SWE-5: turn off atmosphere (Polaris is a planning
                // tool — user wants to see stars 24/7, not the engine's
                // simulated daytime sky tint). Landscape stays ON so
                // the guereins horizon panorama still anchors below-
                // horizon directions visually. Refraction off so
                // RA/Dec ↔ altaz conversions match the catalog values
                // shown elsewhere in Polaris.
                //
                // Side benefit of atmosphere off: it was the painter
                // that multiplied feature colour by brightness, which
                // was washing the FOV rectangles out. With it off the
                // #60a5fa mount blue and #ef4444 target red render at
                // full saturation.
                try {
                    if (stel.core.atmosphere) stel.core.atmosphere.visible = false;
                    if (stel.core.observer) stel.core.observer.refraction = false;
                } catch (envErr) {
                    console.warn('[Sky] could not disable atmosphere/refraction:', envErr);
                }

                try {
                    var core = stel.core;
                    core.stars.addDataSource({ url: SKYDATA_BASE + 'stars' });
                    core.skycultures.addDataSource({
                        url: SKYDATA_BASE + 'skycultures/western',
                        key: 'western'
                    });
                    core.dsos.addDataSource({ url: SKYDATA_BASE + 'dso' });
                    core.landscapes.addDataSource({
                        url: SKYDATA_BASE + 'landscapes/guereins',
                        key: 'guereins'
                    });
                    // The site's own panorama, when one was imported (issue #80).
                    skyLoadSiteLandscape();
                    core.milkyway.addDataSource({
                        url: SKYDATA_BASE + 'surveys/milkyway'
                    });
                    // High-resolution deep-sky background via the DSS
                    // Color HiPS — the "you can see actual nebulae/
                    // galaxies" layer. The bundled milkyway survey is
                    // hips_order=0 only (a single low-res panorama), so
                    // without DSS, zoom just enlarges the same blur.
                    //
                    // OFFLINE-FIRST: if the operator provisioned the
                    // local DSS bundle (scripts/fetch-stellarium-dss.sh
                    // writes surveys/dss/), prefer it so the rich sky
                    // works with no network at the telescope. Otherwise
                    // fall back to streaming from CDS Strasbourg (needs
                    // a connection). We pick by probing the local
                    // properties file first, then register the chosen
                    // source — registration can happen a tick after the
                    // rest of init without issue.
                    //
                    // Visibility is toggled by the parent app via the
                    // 'set-dss-visible' message; default ON.
                    //
                    // Attribution: DSS Color, STScI/NASA, healpixed by
                    // CDS — mirrored in our footer per upstream
                    // stellarium-web data-credits-dialog.vue.
                    // Default background survey = DSS Color, the only survey
                    // with a bundled offline pyramid (surveys/dss). The parent
                    // can switch to other full-sky HiPS surveys at runtime via
                    // the 'set-sky-survey' message (the survey picker); those
                    // are remote-only (no offline bundle). swapSkySurvey does
                    // the REMOTE-FIRST probe: CDS serves every order (real
                    // detail on zoom), the local bundle only holds the coarse
                    // orders the operator downloaded, so we prefer CDS when
                    // reachable and fall back to local only when truly offline.
                    try {
                        swapSkySurvey(core,
                            'https://alasky.cds.unistra.fr/DSS/DSSColor',
                            SKYDATA_BASE + 'surveys/dss');
                    } catch (dssOuter) {
                        console.warn('[Sky] DSS init failed:', dssOuter);
                    }
                    core.minor_planets.addDataSource({
                        url: SKYDATA_BASE + 'mpcorb.dat',
                        key: 'mpc_asteroids'
                    });
                    // Comets: the host answers this path with the orbits it has
                    // from JPL (see COMETS in Program.cs).
                    if (core.comets) {
                        core.comets.addDataSource({
                            url: SKYDATA_BASE + 'CometEls.txt?v=' + Date.now(),
                            key: 'mpc_comets'
                        });
                    }
                    core.planets.addDataSource({
                        url: SKYDATA_BASE + 'surveys/sso/moon',
                        key: 'moon'
                    });
                    core.planets.addDataSource({
                        url: SKYDATA_BASE + 'surveys/sso/sun',
                        key: 'sun'
                    });
                    // Artificial satellites (ISS, Tiangong, the brightest
                    // hundred): TLEs the engine propagates itself. The host
                    // serves this path from its freshest set and forbids
                    // caching; the query string keeps any proxy honest.
                    if (core.satellites) {
                        core.satellites.addDataSource({
                            url: SKYDATA_BASE + 'tle_satellite.jsonl.gz?v=' + Date.now(),
                            key: 'jsonl/sat'
                        });
                    }
                    console.log('[Sky] data sources registered (base: ' + SKYDATA_BASE + ')');
                } catch (dsErr) {
                    console.error('[Sky] addDataSource failed:', dsErr);
                }

                // Constellations ON by default. The engine ships them
                // disabled (lines/labels off, show_only_pointed=true) so
                // out of the box you only ever see ONE constellation, the
                // one under the centre, which is why the sky looked empty.
                // Lines + labels give the ASIAIR/Stellarium look using data
                // already bundled (HIP line indices + IAU names); the
                // artwork overlay (images_visible) stays off by default
                // since the figures can occlude faint DSOs during EAA, the
                // parent app can turn it on via 'set-constellations'.
                try {
                    var consInit = stel.core.constellations;
                    if (consInit) {
                        consInit.show_only_pointed = false;
                        consInit.lines_visible = true;
                        consInit.labels_visible = true;
                        consInit.images_visible = false;
                    }
                } catch (consErr) {
                    console.warn('[Sky] constellation defaults failed:', consErr);
                }

                postToParent({
                    type: 'ready',
                    version: BRIDGE_VERSION,
                    webgl: true,
                    webgl2: true,
                    engineLoaded: true,
                    dataBase: SKYDATA_BASE,
                    __from: 'sky-bridge'
                });
                console.log('[Sky] engine onReady fired — bridge v' + BRIDGE_VERSION);
                // Turn on real-time clock advance. core.time_speed defaults
                // to 0 in stellarium-web-engine (built for snapshot
                // rendering with user-controlled scrubbing), which made
                // the sky freeze at whatever observer.utc the parent last
                // pushed — so the Sun/Moon/planets visibly froze in
                // between the 30 s parent pushes, and a tab-switch left
                // the engine showing a stale sky until the next push or
                // a page reload. With time_speed = 1, the engine
                // advances observer.tt at real-time rate every frame
                // and the parent's periodic push only serves as a
                // drift-correction.
                try {
                    stel.core.time_speed = 1;
                    console.log('[Sky] time_speed = 1 (real-time clock)');
                } catch (e) {
                    console.warn('[Sky] could not set time_speed=1', e);
                }
                // SWE-5: install the change-hook that emits 'center'
                // when the user drags the sky. Must run AFTER stel is
                // populated; before that stel.change is undefined.
                skyInstallChangeHook();
                // SWE-4: flush any RPC messages the parent queued while
                // we were initialising (Polaris's first set-observer /
                // set-time tick typically fires within the first second
                // of page load, well before the engine onReady completes).
                skyDrainPending();
                // SWE-5: emit an initial 'center' so the parent can
                // seed its skyTarget unconditionally — without this,
                // the change-hook never fires unless observer.yaw/pitch
                // mutate (which they don't on a fresh boot before any
                // look-at), so skyTarget stays null and the red target
                // rectangle is never drawn. Retry a few times in case
                // the engine's coords aren't valid right at onReady.
                var initialCentreTries = 0;
                var emitInitialCentre = function () {
                    var c = skyGetCenter();
                    if (c) {
                        postToParent({
                            type: 'center',
                            center: c,
                            fromDrag: true,
                            __from: 'sky-bridge'
                        });
                        console.log('[Sky] initial centre emitted: RA='
                            + c.raDeg.toFixed(2) + '° Dec=' + c.decDeg.toFixed(2)
                            + '° FOV=' + c.fovDeg.toFixed(2) + '°');
                        return;
                    }
                    initialCentreTries++;
                    if (initialCentreTries < 10) {
                        setTimeout(emitInitialCentre, 100);
                    } else {
                        console.warn('[Sky] gave up trying to emit initial centre after 10 tries');
                    }
                };
                setTimeout(emitInitialCentre, 50);
            }

            var modulePromise = window.StelWebEngine({
                wasmFile: skyBaseUrl() + 'js/wasm/stellarium-web-engine.wasm',
                canvas: document.getElementById('stel-canvas'),
                print: function (s) { console.log('[Sky emcc stdout]', s); },
                printErr: function (s) { console.error('[Sky emcc stderr]', s); },
                onAbort: function (what) { console.error('[Sky emcc ABORT]', what); },
                monitorRunDependencies: function (left) {
                    console.log('[Sky emcc runDependencies] now=' + left);
                },
                onReady: onEngineReady
            });
            // StelWebEngine returns Module.ready (a Promise). If init
            // never completes, the promise stays pending forever — but
            // if WASM compile/instantiate or _core_init rejects, the
            // promise carries the real error. Catch it so we see it.
            if (modulePromise && typeof modulePromise.then === 'function') {
                modulePromise.then(
                    function (mod) {
                        console.log('[Sky] Module.ready RESOLVED. Module state:');
                        console.log('  _core_init:', typeof mod._core_init);
                        console.log('  GL:', typeof mod.GL,
                                    'createContext:', typeof (mod.GL && mod.GL.createContext));
                        console.log('  getModule:', typeof mod.getModule);
                        console.log('  canvas attached:', !!mod.canvas);
                        console.log('  Module.core:', typeof mod.core,
                                    'Module.observer:', typeof mod.observer);
                        console.log('  Module.onReady:', typeof mod.onReady,
                                    'window.__stel:', typeof window.__stel);
                        // Workaround: in this minified build of
                        // stellarium-web-engine the trailing
                        // "if (Module.onReady) Module.onReady(Module)"
                        // inside onRuntimeInitialized doesn't fire even
                        // when Module.core is set (verified by
                        // diagnostic). Drive it ourselves with the
                        // resolved Module — onEngineReady is idempotent
                        // so it's a no-op if the engine ever does call
                        // us first.
                        if (mod.core && !window.__stel) {
                            console.log('[Sky] Module.core set but our onReady never fired. '
                                + 'Driving it manually with the resolved Module.');
                            try { onEngineReady(mod); }
                            catch (e) { console.error('[Sky] manual onEngineReady THREW:', e,
                                '\n  stack:', e && e.stack); }
                        }
                    },
                    function (err) { console.error('[Sky] Module.ready REJECTED:', err); }
                );
                // Catch any unhandled rejections from emscripten's
                // internal promise chain that don't surface through .then
                window.addEventListener('unhandledrejection', function (ev) {
                    console.error('[Sky] unhandledrejection:', ev.reason);
                });
                // Same for uncaught synchronous errors after the promise
                // resolved (engine onRuntimeInitialized lives in an async
                // tick triggered by the asset preload callback).
                window.addEventListener('error', function (ev) {
                    console.error('[Sky] window.onerror:', ev.message,
                        'at', ev.filename + ':' + ev.lineno + ':' + ev.colno,
                        ev.error && ev.error.stack);
                });
            }
            // Watchdog: if onReady doesn't fire in 10s, log a hint so
            // we don't sit forever wondering why the sky's blank.
            setTimeout(function () {
                if (!window.__stel) {
                    console.warn('[Sky] WATCHDOG: 10s elapsed and onReady never fired. '
                        + 'Check [Sky emcc runDependencies] logs above — '
                        + 'a stuck >0 value means an asset preload never resolved.');
                }
            }, 10000);
        } catch (e) {
            console.error('[Sky] StelWebEngine init failed:', e);
            setStatus('Sky engine init failed — see DevTools console.');
            postToParent({
                type: 'ready',
                version: BRIDGE_VERSION,
                webgl: true,
                webgl2: true,
                engineLoaded: false,
                engineMissing: false,
                engineInitError: String(e && e.message || e),
                __from: 'sky-bridge'
            });
        }
    }

    // Fire bootBridge() as soon as the DOM is ready. If the document is
    // already past 'loading' (sky-bridge.js cached + parsed after
    // DOMContentLoaded), run synchronously on the next microtask so we
    // don't lose the boot. Otherwise wait for DOMContentLoaded — the
    // canvas is in the DOM by then; window 'load' is the wrong signal
    // because dev-time injections (BrowserLink SignalR) can keep
    // pending XHRs open and indefinitely delay it.
    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', bootBridge);
    } else {
        Promise.resolve().then(bootBridge);
    }
})();
