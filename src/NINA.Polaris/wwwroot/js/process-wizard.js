// process-wizard.js, the client-side engine behind the STUDIO processing
// wizard (Process in the Studio Files bar).
//
// The browser downloads the stack's pixels once and every step runs here:
// crop, the blends that put a live slider on the AI steps, colour, stretch,
// the final adjustments and the 16-bit TIFF. The AI models themselves run
// through OnnxRegistry (onnx-pipelines.js); the host only plate solves and
// measures the colour calibration, because those need the solver and the
// star catalogues it holds.
//
// An image is { px, w, h, ch }, with px planar (R plane, G plane, B plane):
//   - full resolution: Uint16Array, 0..65535, what the AI pipelines take;
//   - preview proxy:   Float32Array, 0..1, small enough to redo per slider move.
//
// Exposes: window.PolarisProcess

(function () {
    'use strict';

    const clamp01 = (v) => (v < 0 ? 0 : v > 1 ? 1 : v);
    const isFloat = (img) => img.px instanceof Float32Array;

    // ─── Geometry ────────────────────────────────────────────────────

    // Largest rectangle that holds only stacked pixels: a pixel is valid when
    // any channel is above the threshold, and the stacking borders (where no
    // sub reached) are 0. Same algorithm as NINA.Image AutoCrop: a histogram
    // per row and a stack, O(W·H). margin shrinks the result inward.
    function autoCropRect(img, threshold = 0, margin = 0) {
        const { w, h, ch, px } = img;
        const plane = w * h;
        const thr = isFloat(img) ? threshold / 65535 : threshold;
        const valid = new Uint8Array(plane);
        let anyInvalid = false;
        for (let i = 0; i < plane; i++) {
            let v = 0;
            for (let c = 0; c < ch; c++) if (px[c * plane + i] > thr) { v = 1; break; }
            valid[i] = v;
            if (!v) anyInvalid = true;
        }
        let best = { x: 0, y: 0, w, h };
        if (anyInvalid) {
            const heights = new Int32Array(w);
            const stStart = new Int32Array(w + 1), stH = new Int32Array(w + 1);
            let bestArea = 0;
            for (let y = 0; y < h; y++) {
                const row = y * w;
                for (let x = 0; x < w; x++) heights[x] = valid[row + x] ? heights[x] + 1 : 0;
                let sp = 0;
                for (let x = 0; x <= w; x++) {
                    const hh = x < w ? heights[x] : 0;
                    let start = x;
                    while (sp > 0 && stH[sp - 1] > hh) {
                        sp--;
                        const area = stH[sp] * (x - stStart[sp]);
                        if (area > bestArea) {
                            bestArea = area;
                            best = { x: stStart[sp], y: y - stH[sp] + 1, w: x - stStart[sp], h: stH[sp] };
                        }
                        start = stStart[sp];
                    }
                    stStart[sp] = start; stH[sp] = hh; sp++;
                }
            }
            if (bestArea <= 0) best = { x: 0, y: 0, w, h };
        }
        if (margin > 0) {
            let x = best.x + margin, y = best.y + margin;
            let rw = Math.max(1, best.w - 2 * margin), rh = Math.max(1, best.h - 2 * margin);
            x = Math.min(Math.max(0, x), w - 1); y = Math.min(Math.max(0, y), h - 1);
            best = { x, y, w: Math.min(rw, w - x), h: Math.min(rh, h - y) };
        }
        return best;
    }

    function crop(img, r) {
        const x0 = Math.max(0, Math.round(r.x)), y0 = Math.max(0, Math.round(r.y));
        const cw = Math.max(1, Math.min(img.w - x0, Math.round(r.w)));
        const chh = Math.max(1, Math.min(img.h - y0, Math.round(r.h)));
        const out = new img.px.constructor(cw * chh * img.ch);
        const plane = img.w * img.h, oplane = cw * chh;
        for (let c = 0; c < img.ch; c++) {
            for (let y = 0; y < chh; y++) {
                const s = c * plane + (y0 + y) * img.w + x0;
                out.set(img.px.subarray(s, s + cw), c * oplane + y * cw);
            }
        }
        return { px: out, w: cw, h: chh, ch: img.ch };
    }

    // A rectangle of img as floats 0..1, for drawing a zoomed-in region at
    // full resolution. r is clamped to the image.
    function cropFloat(img, r) {
        const x0 = Math.max(0, Math.min(img.w - 1, r.x | 0));
        const y0 = Math.max(0, Math.min(img.h - 1, r.y | 0));
        const w = Math.max(1, Math.min(img.w - x0, Math.ceil(r.w)));
        const h = Math.max(1, Math.min(img.h - y0, Math.ceil(r.h)));
        const out = new Float32Array(w * h * img.ch);
        const sc = isFloat(img) ? 1 : 1 / 65535;
        const plane = img.w * img.h, oplane = w * h;
        for (let c = 0; c < img.ch; c++) {
            for (let y = 0; y < h; y++) {
                const s = c * plane + (y0 + y) * img.w + x0, o = c * oplane + y * w;
                for (let x = 0; x < w; x++) out[o + x] = img.px[s + x] * sc;
            }
        }
        return { px: out, w, h, ch: img.ch, x: x0, y: y0 };
    }

    // ─── Preview proxy ───────────────────────────────────────────────

    // Box-downsample to at most maxDim on the long side, as floats 0..1.
    // factor is the integer reduction, so proxy coordinates map back to the
    // full image by multiplying.
    function toProxy(img, maxDim = 1600) {
        const f = Math.max(1, Math.ceil(Math.max(img.w, img.h) / maxDim));
        const w = Math.max(1, Math.floor(img.w / f)), h = Math.max(1, Math.floor(img.h / f));
        const out = new Float32Array(w * h * img.ch);
        const scale = (isFloat(img) ? 1 : 1 / 65535) / (f * f);
        const plane = img.w * img.h, oplane = w * h;
        const rowSum = new Float64Array(w);
        for (let c = 0; c < img.ch; c++) {
            const base = c * plane;
            for (let y = 0; y < h; y++) {
                rowSum.fill(0);
                for (let dy = 0; dy < f; dy++) {
                    const r = base + (y * f + dy) * img.w;
                    for (let x = 0, sx = 0; x < w; x++) {
                        let s = 0;
                        for (let dx = 0; dx < f; dx++, sx++) s += img.px[r + sx];
                        rowSum[x] += s;
                    }
                }
                const o = c * oplane + y * w;
                for (let x = 0; x < w; x++) out[o + x] = rowSum[x] * scale;
            }
        }
        return { px: out, w, h, ch: img.ch, factor: f };
    }

    // ─── Blends ──────────────────────────────────────────────────────

    // out = a + t·(b − a). Every AI step's slider is this blend between the
    // step's input and the model's output, so the preview needs only the two
    // proxies, and the full-resolution commit is the same formula.
    function lerp(a, b, t, out) {
        const A = a.px, B = b.px;
        const O = out ? out.px : new A.constructor(A.length);
        if (O instanceof Uint16Array) {
            for (let i = 0; i < A.length; i++) {
                const v = A[i] + t * (B[i] - A[i]);
                O[i] = v <= 0 ? 0 : v >= 65535 ? 65535 : (v + 0.5) | 0;
            }
        } else {
            for (let i = 0; i < A.length; i++) O[i] = A[i] + t * (B[i] - A[i]);
        }
        return out || { px: O, w: a.w, h: a.h, ch: a.ch };
    }

    // ─── Statistics ──────────────────────────────────────────────────

    // Median and MAD per channel, in 0..1, from an evenly strided sample.
    function channelStats(img, maxSamples = 400000) {
        const plane = img.w * img.h;
        const step = Math.max(1, Math.floor(plane / maxSamples));
        const scale = isFloat(img) ? 1 : 1 / 65535;
        const out = [];
        for (let c = 0; c < img.ch; c++) {
            const n = Math.floor(plane / step);
            const s = new Float32Array(n);
            for (let i = 0, j = c * plane; i < n; i++, j += step) s[i] = img.px[j] * scale;
            s.sort();
            const median = s[n >> 1] || 0;
            for (let i = 0; i < n; i++) s[i] = Math.abs(s[i] - median);
            s.sort();
            out.push({ median, mad: s[n >> 1] || 0 });
        }
        return out;
    }

    // ─── Pixel kernels ───────────────────────────────────────────────

    // Run kernel(v) on every pixel; v holds the pixel's channel values in
    // 0..1 and the kernel rewrites them in place. src and dst may be the
    // same image (in-place) and may differ in type (u16 in, u16 out, or
    // f32 in, f32 out).
    function mapPixels(src, dst, kernel) {
        const plane = src.w * src.h, ch = src.ch;
        const S = src.px, D = dst.px;
        const inS = S instanceof Float32Array ? 1 : 1 / 65535;
        const toU16 = D instanceof Uint16Array;
        const v = new Float64Array(3);
        for (let i = 0; i < plane; i++) {
            for (let c = 0; c < ch; c++) v[c] = S[c * plane + i] * inS;
            kernel(v, ch);
            for (let c = 0; c < ch; c++) {
                const x = v[c] < 0 ? 0 : v[c] > 1 ? 1 : v[c];
                D[c * plane + i] = toU16 ? (x * 65535 + 0.5) | 0 : x;
            }
        }
        return dst;
    }

    // Colour calibration: y = (x − bg)·gain + pedestal per channel. bg is each
    // channel's sky level, measured on the current (gradient-free) image, so
    // the sky comes out neutral; gain is the white balance the host measured
    // with PCC or SPCC (1,1,1 for background neutralisation only).
    //
    // gains: null for background neutralisation only, 'auto' for the white
    // balance autoWhiteBalance() reads off the image, or [r, g, b].
    // `balanced` says whether the result has a white balance, so the caller
    // knows when the three channels can be shown with one linked stretch.
    function colourParams(img, gains) {
        const st = channelStats(img);
        const bg = st.map(s => s.median);
        const wb = gains === 'auto' ? autoWhiteBalance(img, st) : null;
        let g = wb ? wb : gains && gains !== 'auto' && gains.length === 3 ? gains.slice() : [1, 1, 1];
        // Keep green where it was, so the calibration changes the colour
        // and not the brightness.
        if (g[1] > 0) g = g.map(x => x / g[1]);
        const ped = bg.reduce((a, b) => a + b, 0) / bg.length;
        // An automatic balance that found too few stars isn't one.
        const balanced = img.ch === 3 && (gains === 'auto' ? !!wb : gains != null);
        return { off: bg, gain: g, ped, balanced };
    }

    // White balance from the image itself, for a stack that hasn't been
    // plate solved. A one-shot-colour sensor records green far stronger
    // than red, so its raw stack is green or cyan once the three channels
    // share one stretch. The stars, taken together, are close to white.
    //
    // A star is measured against its own surroundings: each channel minus
    // its 13x13 box average. That takes out the sky, the gradient and a
    // large nebula, which all change slowly, and leaves the stars; the
    // noise is the MAD of that same high-pass, because the MAD of the whole
    // frame measures the gradient and the nebula, not the noise (on a raw
    // M42 sub it put the limit so high that 4 pixels passed). For every
    // unsaturated pixel more than 10 sigma above its surroundings in all
    // three channels, it takes R/G and B/G, and the gains make the median
    // of those ratios 1. Gains are relative to green and kept within
    // 0.2..5; when there are too few stars to trust, it returns null.
    function autoWhiteBalance(img) {
        if (img.ch !== 3) return null;
        const w = img.w, h = img.h, plane = w * h, P = img.px, sc = isFloat(img) ? 1 : 1 / 65535;
        const hp = [], lim = [];
        for (let c = 0; c < 3; c++) {
            const x = new Float32Array(plane);
            for (let i = 0; i < plane; i++) x[i] = P[c * plane + i] * sc;
            const blur = boxBlur(x, w, h, 6);
            for (let i = 0; i < plane; i++) blur[i] = x[i] - blur[i];
            hp.push(blur);
            const step = Math.max(1, Math.floor(plane / 200000)), n = Math.floor(plane / step);
            const s = new Float32Array(n);
            for (let i = 0, j = 0; i < n; i++, j += step) s[i] = Math.abs(blur[j]);
            s.sort();
            lim.push(10 * Math.max(1.4826 * (s[n >> 1] || 0), 1e-5));
        }
        const rg = [], bg = [];
        for (let i = 0; i < plane; i++) {
            if (P[i] * sc > 0.95 || P[plane + i] * sc > 0.95 || P[2 * plane + i] * sc > 0.95) continue;
            const dr = hp[0][i], dg = hp[1][i], db = hp[2][i];
            if (dr < lim[0] || dg < lim[1] || db < lim[2]) continue;
            rg.push(dr / dg); bg.push(db / dg);
        }
        if (rg.length < 30) return null;
        const median = (a) => { a.sort((x, y) => x - y); return a[a.length >> 1]; };
        const keep = (x) => Math.min(5, Math.max(0.2, x));
        return [keep(1 / median(rg)), 1, keep(1 / median(bg))];
    }

    // Box average of one plane over a (2r+1)x(2r+1) window, with running
    // sums in both directions; the window shrinks at the edges.
    function boxBlur(x, w, h, r) {
        const tmp = new Float32Array(w * h), out = new Float32Array(w * h);
        for (let y = 0; y < h; y++) {
            const row = y * w;
            let sum = 0, n = 0;
            for (let i = 0; i <= Math.min(r, w - 1); i++) { sum += x[row + i]; n++; }
            for (let i = 0; i < w; i++) {
                tmp[row + i] = sum / n;
                const add = i + r + 1, sub = i - r;
                if (add < w) { sum += x[row + add]; n++; }
                if (sub >= 0) { sum -= x[row + sub]; n--; }
            }
        }
        for (let i = 0; i < w; i++) {
            let sum = 0, n = 0;
            for (let y = 0; y <= Math.min(r, h - 1); y++) { sum += tmp[y * w + i]; n++; }
            for (let y = 0; y < h; y++) {
                out[y * w + i] = sum / n;
                const add = y + r + 1, sub = y - r;
                if (add < h) { sum += tmp[add * w + i]; n++; }
                if (sub >= 0) { sum -= tmp[sub * w + i]; n--; }
            }
        }
        return out;
    }
    function colourKernel(p) {
        return (v, ch) => {
            for (let c = 0; c < ch; c++) v[c] = (v[c] - p.off[c]) * p.gain[c] + p.ped;
        };
    }

    // Midtones transfer function (PixInsight's MTF): maps x so that m lands
    // on 0.5, keeping 0 and 1 fixed.
    function mtf(m, x) {
        if (x <= 0) return 0;
        if (x >= 1) return 1;
        return ((m - 1) * x) / ((2 * m - 1) * x - m);
    }

    // Auto stretch, the screen-transfer recipe: clip the shadows a few MADs
    // under the median, then pick the midtone so the median lands on the
    // target background. Linked uses one curve for all channels, which keeps
    // a calibrated colour balance; unlinked neutralises each channel.
    // opts.stats: channelStats(img) already computed, so a slider move
    // doesn't sort the image again.
    function stretchParams(img, opts = {}) {
        const target = opts.targetBg != null ? opts.targetBg : 0.2;
        const k = opts.shadowsSigma != null ? opts.shadowsSigma : 2.8;
        const st = opts.stats || channelStats(img);
        const one = (median, mad) => {
            const c0 = Math.max(0, Math.min(median - k * 1.4826 * mad, 0.99));
            const x0 = clamp01((median - c0) / (1 - c0));
            return { c0, m: x0 > 0 ? mtf(target, x0) : 0.5 };
        };
        let per;
        if (opts.linked !== false && st.length === 3) {
            const med = (st[0].median + st[1].median + st[2].median) / 3;
            const mad = (st[0].mad + st[1].mad + st[2].mad) / 3;
            const p = one(med, mad);
            per = [p, p, p];
        } else {
            per = st.map(s => one(s.median, s.mad));
        }
        return { c0: per.map(p => p.c0), m: per.map(p => p.m) };
    }
    function stretchKernel(p) {
        return (v, ch) => {
            for (let c = 0; c < ch; c++) {
                const c0 = p.c0[c];
                v[c] = mtf(p.m[c], clamp01((v[c] - c0) / (1 - c0)));
            }
        };
    }

    // ─── Final adjustments (the editor's main sliders) ───────────────

    // Same tone math as the editor (NINA.Image EditPipeline.BuildLightLut),
    // in floats: black/white point levels, then exposure, contrast,
    // highlights, shadows. Sliders are -1..1 except exposure (EV) and the
    // two points (0..1).
    function adjustLut(p) {
        const N = 4096;
        const lut = new Float32Array(N + 1);
        const bp = p.black || 0, wp = p.white != null ? p.white : 1;
        const span = Math.max(1e-4, wp - bp);
        const expGain = Math.pow(2, p.exposure || 0);
        const k = p.contrast || 0, hi = p.highlights || 0, sh = p.shadows || 0;
        for (let i = 0; i <= N; i++) {
            let v = clamp01((i / N - bp) / span);
            v *= expGain;
            if (Math.abs(k) > 1e-4) {
                const vc = clamp01(v);
                if (k > 0) {
                    const s = vc * vc * (3 - 2 * vc);
                    v = vc + (s - vc) * k;
                } else {
                    const mid = 0.5 + (vc - 0.5) * 0.5;
                    v = vc + (mid - vc) * (-k);
                }
            }
            if (Math.abs(hi) > 1e-4 && v > 0.5) {
                const t = (v - 0.5) * 2;
                v = 0.5 + (v - 0.5) * (1 + hi * 0.5) - hi * 0.15 * t * t;
            }
            if (Math.abs(sh) > 1e-4 && v < 0.5) {
                const t = (0.5 - v) * 2;
                v = 0.5 - (0.5 - v) * (1 - sh * 0.5) + sh * 0.15 * t * t;
            }
            lut[i] = clamp01(v);
        }
        return lut;
    }

    function rgbToHsl(r, g, b, o) {
        const max = Math.max(r, g, b), min = Math.min(r, g, b);
        const l = (max + min) / 2;
        let h = 0, s = 0;
        if (max !== min) {
            const d = max - min;
            s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
            if (max === r) h = (g - b) / d + (g < b ? 6 : 0);
            else if (max === g) h = (b - r) / d + 2;
            else h = (r - g) / d + 4;
            h /= 6;
        }
        o[0] = h; o[1] = s; o[2] = l;
    }
    function hue2rgb(p, q, t) {
        if (t < 0) t += 1;
        if (t > 1) t -= 1;
        if (t < 1 / 6) return p + (q - p) * 6 * t;
        if (t < 1 / 2) return q;
        if (t < 2 / 3) return p + (q - p) * (2 / 3 - t) * 6;
        return p;
    }

    function adjustKernel(p) {
        const lut = adjustLut(p);
        const N = lut.length - 1;
        const vib = p.vibrance || 0, sat = p.saturation || 0;
        const satMul = 1 + sat;
        const hsl = new Float64Array(3);
        const tone = (x) => {
            const f = clamp01(x) * N;
            const i = f | 0;
            return i >= N ? lut[N] : lut[i] + (lut[i + 1] - lut[i]) * (f - i);
        };
        return (v, ch) => {
            for (let c = 0; c < ch; c++) v[c] = tone(v[c]);
            if (ch !== 3 || (Math.abs(vib) < 1e-4 && Math.abs(sat) < 1e-4)) return;
            rgbToHsl(v[0], v[1], v[2], hsl);
            let s = hsl[1];
            if (Math.abs(vib) > 1e-4) s = clamp01(s + vib * (1 - s) * 0.5);
            if (Math.abs(sat) > 1e-4) s = clamp01(s * satMul);
            const h = hsl[0], l = hsl[2];
            if (s === 0) { v[0] = v[1] = v[2] = l; return; }
            const q = l < 0.5 ? l * (1 + s) : l + s - l * s;
            const pp = 2 * l - q;
            v[0] = hue2rgb(pp, q, h + 1 / 3);
            v[1] = hue2rgb(pp, q, h);
            v[2] = hue2rgb(pp, q, h - 1 / 3);
        };
    }

    // ─── Display ─────────────────────────────────────────────────────

    // Per-channel 4096-entry display LUT from a stretch (or identity when the
    // image is already stretched).
    function displayLuts(stf, ch) {
        const luts = [];
        for (let c = 0; c < ch; c++) {
            const lut = new Uint8ClampedArray(4097);
            for (let i = 0; i <= 4096; i++) {
                let x = i / 4096;
                if (stf) x = mtf(stf.m[c], clamp01((x - stf.c0[c]) / (1 - stf.c0[c])));
                lut[i] = x * 255 + 0.5;
            }
            luts.push(lut);
        }
        return luts;
    }

    // Paint a proxy into an ImageData of the same size. With `before`, the
    // part left of split (0..1) shows the before image, for the comparison
    // divider. Both sides use the same display stretch, so the difference
    // on screen is the step's, not the screen stretch's.
    function render(after, imageData, stf, before, split) {
        const { w, h, ch } = after;
        const plane = w * h;
        const luts = displayLuts(stf, ch);
        const d = imageData.data;
        const cut = before ? Math.round(clamp01(split) * w) : 0;
        // A full-resolution u16 image renders too (the JPEG export).
        const K = 4096 * (isFloat(after) ? 1 : 1 / 65535);
        const q = (x) => { const i = (x * K) | 0; return i < 0 ? 0 : i > 4096 ? 4096 : i; };
        for (let y = 0; y < h; y++) {
            for (let x = 0; x < w; x++) {
                const i = y * w + x;
                const src = (x < cut ? before : after).px;
                const o = i * 4;
                if (ch === 3) {
                    d[o] = luts[0][q(src[i])];
                    d[o + 1] = luts[1][q(src[plane + i])];
                    d[o + 2] = luts[2][q(src[2 * plane + i])];
                } else {
                    const g = luts[0][q(src[i])];
                    d[o] = d[o + 1] = d[o + 2] = g;
                }
                d[o + 3] = 255;
            }
        }
        if (before && cut > 0 && cut < w) {
            for (let y = 0; y < h; y++) {
                const o = (y * w + cut) * 4;
                d[o] = 255; d[o + 1] = 255; d[o + 2] = 255;
            }
        }
    }

    // ─── Export ──────────────────────────────────────────────────────

    // Baseline little-endian TIFF, uncompressed, one strip, RGB (or gray)
    // interleaved at 16 bits per sample: what Lightroom and Photoshop open
    // as a 16-bit document. Same tag set as NINA.Image TiffWriter.
    function tiff16(img) {
        const { w, h, ch } = img;
        const plane = w * h;
        const spp = ch === 3 ? 3 : 1;
        const stripBytes = plane * spp * 2;
        const entries = 13;
        const ifdOff = 8 + stripBytes;                     // always even
        const ifdSize = 2 + entries * 12 + 4;
        const xRes = ifdOff + ifdSize, yRes = xRes + 8, bpsOff = yRes + 8;
        const total = bpsOff + (spp === 3 ? 6 : 0);
        const buf = new ArrayBuffer(total);
        const dv = new DataView(buf);
        dv.setUint8(0, 0x49); dv.setUint8(1, 0x49);
        dv.setUint16(2, 42, true);
        dv.setUint32(4, ifdOff, true);
        const pix = new Uint16Array(buf, 8, plane * spp);  // 8 is 2-aligned
        const src = img.px;
        const isF = src instanceof Float32Array;
        for (let i = 0; i < plane; i++) {
            for (let c = 0; c < spp; c++) {
                const v = src[c * plane + i];
                pix[i * spp + c] = isF ? (clamp01(v) * 65535 + 0.5) | 0 : v;
            }
        }
        let o = ifdOff;
        dv.setUint16(o, entries, true); o += 2;
        const entry = (tag, type, count, value) => {
            dv.setUint16(o, tag, true); dv.setUint16(o + 2, type, true);
            dv.setUint32(o + 4, count, true);
            if (type === 3 && count === 1) { dv.setUint16(o + 8, value, true); dv.setUint16(o + 10, 0, true); }
            else dv.setUint32(o + 8, value, true);
            o += 12;
        };
        entry(256, 3, 1, w);
        entry(257, 3, 1, h);
        if (spp === 3) entry(258, 3, 3, bpsOff); else entry(258, 3, 1, 16);
        entry(259, 3, 1, 1);
        entry(262, 3, 1, spp === 3 ? 2 : 1);
        entry(273, 4, 1, 8);
        entry(277, 3, 1, spp);
        entry(278, 3, 1, h);
        entry(279, 4, 1, stripBytes);
        entry(282, 5, 1, xRes);
        entry(283, 5, 1, yRes);
        entry(284, 3, 1, 1);
        entry(296, 3, 1, 2);
        dv.setUint32(o, 0, true);
        dv.setUint32(xRes, 72, true); dv.setUint32(xRes + 4, 1, true);
        dv.setUint32(yRes, 72, true); dv.setUint32(yRes + 4, 1, true);
        if (spp === 3) for (let c = 0; c < 3; c++) dv.setUint16(bpsOff + c * 2, 16, true);
        return new Blob([buf], { type: 'image/tiff' });
    }

    // 8-bit JPEG through a canvas. Browsers cap canvas area (iOS at about
    // 16 MP), so a larger image is reduced to fit first.
    async function jpeg(img, quality = 0.92, maxPixels = 16e6) {
        let src = img;
        if (img.w * img.h > maxPixels) {
            src = toProxy(img, Math.floor(Math.max(img.w, img.h) * Math.sqrt(maxPixels / (img.w * img.h))));
        }
        const canvas = document.createElement('canvas');
        canvas.width = src.w; canvas.height = src.h;
        const ctx = canvas.getContext('2d');
        const id = ctx.createImageData(src.w, src.h);
        render(src, id, null, null, 0);
        ctx.putImageData(id, 0, 0);
        return await new Promise(res => canvas.toBlob(res, 'image/jpeg', quality));
    }

    window.PolarisProcess = {
        autoCropRect, crop, cropFloat, toProxy, lerp, channelStats, mapPixels,
        colourParams, colourKernel, autoWhiteBalance, mtf, stretchParams, stretchKernel,
        adjustLut, adjustKernel, render, tiff16, jpeg,
    };
})();
