// Tests for the STUDIO processing wizard's engine (js/process-wizard.js).
//
// The file is a browser script that sets window.PolarisProcess, so it runs
// here in a vm context with a stub window and Blob.
//
//   node scripts/tests/process-wizard-test.mjs
//
// What is guarded here:
//   * auto crop finds the stacking borders, and crop copies every plane
//   * the AI slider blend clamps into 16 bits instead of wrapping around
//   * background neutralisation lands every channel's sky on one level
//   * the automatic white balance makes the stars of an unbalanced
//     one-shot-colour stack white, and doesn't claim a balance without stars
//   * the auto stretch puts the median on the target background
//   * the adjustments are the identity at their defaults
//   * the TIFF is a 16-bit interleaved RGB baseline TIFF

import fs from 'node:fs';
import path from 'node:path';
import vm from 'node:vm';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const SRC = path.join(here, '..', '..', 'src', 'NINA.Polaris', 'wwwroot', 'js', 'process-wizard.js');
const ctx = { window: {}, Blob, Float32Array, Uint16Array, Uint8Array, Int32Array, Float64Array,
              Uint8ClampedArray, Math, DataView, ArrayBuffer, console };
vm.createContext(ctx);
vm.runInContext(fs.readFileSync(SRC, 'utf8'), ctx);
const P = ctx.window.PolarisProcess;

let fails = 0;
const ok = (m) => console.log('  ok   ' + m);
const bad = (m) => { console.log('  FAIL ' + m); fails++; };
const eq = (a, b, m) => (JSON.stringify(a) === JSON.stringify(b) ? ok(m) : bad(`${m}: ${JSON.stringify(a)} vs ${JSON.stringify(b)}`));
const near = (a, b, eps, m) => (Math.abs(a - b) <= eps ? ok(m) : bad(`${m}: ${a} vs ${b} (tol ${eps})`));

// An RGB image with a 3 px black border left, 2 px top, 1 px right/bottom.
function bordered(w, h) {
    const px = new Uint16Array(w * h * 3);
    for (let c = 0; c < 3; c++)
        for (let y = 0; y < h; y++)
            for (let x = 0; x < w; x++)
                px[c * w * h + y * w + x] = (x < 3 || y < 2 || x >= w - 1 || y >= h - 1) ? 0 : 1000 + c * 100 + x;
    return { px, w, h, ch: 3 };
}

console.log('auto crop and crop');
{
    const img = bordered(40, 30);
    eq(P.autoCropRect(img, 0, 0), { x: 3, y: 2, w: 36, h: 27 }, 'finds the borders');
    eq(P.autoCropRect(img, 0, 2), { x: 5, y: 4, w: 32, h: 23 }, 'margin shrinks inward');
    const c = P.crop(img, { x: 3, y: 2, w: 36, h: 27 });
    eq([c.w, c.h, c.ch, c.px.length], [36, 27, 3, 36 * 27 * 3], 'cropped size');
    eq(c.px[0], 1000 + 3, 'R top-left is the first stacked pixel');
    eq(c.px[36 * 27 * 2], 1200 + 3, 'B plane copied too');
}

console.log('blend');
{
    const a = { px: new Uint16Array([100, 60000, 30000]), w: 3, h: 1, ch: 1 };
    const b = { px: new Uint16Array([0, 65535, 10000]), w: 3, h: 1, ch: 1 };
    const out = { px: new Uint16Array(3), w: 3, h: 1, ch: 1 };
    P.lerp(a, b, 0.5, out);
    eq(Array.from(out.px), [50, 62768, 20000], 'half way');
    P.lerp(a, b, 2, out);
    eq(Array.from(out.px), [0, 65535, 0], 'past the ends it clamps, it does not wrap');
}

console.log('colour: background neutralisation');
{
    // Sky R 0.10, G 0.20, B 0.05 with a few bright pixels.
    const n = 1000, px = new Float32Array(n * 3);
    for (let i = 0; i < n; i++) {
        const star = i % 97 === 0 ? 0.5 : 0;
        px[i] = 0.10 + star; px[n + i] = 0.20 + star; px[2 * n + i] = 0.05 + star;
    }
    const img = { px, w: n, h: 1, ch: 3 };
    const prm = P.colourParams(img, null);
    const out = P.mapPixels(img, { px: new Float32Array(n * 3), w: n, h: 1, ch: 3 }, P.colourKernel(prm));
    near(out.px[1], out.px[n + 1], 1e-6, 'sky R equals G');
    near(out.px[1], out.px[2 * n + 1], 1e-6, 'sky R equals B');
    const g = P.colourParams(img, [1.2, 2.0, 0.8]).gain;
    eq(g.map(v => +v.toFixed(3)), [0.6, 1, 0.4], 'gains are taken relative to green');
    eq([P.colourParams(img, null).balanced, P.colourParams(img, [1, 1, 1]).balanced], [false, true],
       'only a white balance counts as balanced');
}

console.log('colour: automatic white balance');
{
    // A one-shot-colour stack without white balance: white stars recorded at
    // R 0.5, G 1.0, B 0.8 of their brightness, over a noisy sky.
    const n = 40000, px = new Float32Array(n * 3);
    let seed = 7;
    const rnd = () => ((seed = (seed * 16807) % 2147483647) / 2147483647);
    const resp = [0.5, 1.0, 0.8];
    for (let i = 0; i < n; i++) {
        const star = i % 50 === 0 ? 0.1 + 0.6 * rnd() : 0;
        for (let c = 0; c < 3; c++) px[c * n + i] = 0.05 + (rnd() - 0.5) * 0.004 + star * resp[c];
    }
    const img = { px, w: n, h: 1, ch: 3 };
    const wb = P.autoWhiteBalance(img);
    near(wb[0], 2.0, 0.05, 'red gain undoes the weak red');
    near(wb[2], 1.25, 0.03, 'blue gain undoes the weak blue');
    const prm = P.colourParams(img, 'auto');
    const out = P.mapPixels(img, { px: new Float32Array(n * 3), w: n, h: 1, ch: 3 }, P.colourKernel(prm));
    const s = 1000;  // a star pixel
    near(out.px[s] - prm.ped, out.px[n + s] - prm.ped, 0.01, 'a star comes out white (R = G)');
    near(out.px[2 * n + s] - prm.ped, out.px[n + s] - prm.ped, 0.01, 'a star comes out white (B = G)');
    // A raw sub: a strong light-pollution gradient that differs per channel,
    // far larger than the noise. The stars still set the balance.
    {
        const W = 400, H = 300, plane = W * H, g2 = new Float32Array(plane * 3);
        const lp = [0.30, 0.20, 0.10];
        for (let y = 0; y < H; y++) for (let x = 0; x < W; x++) {
            const i = y * W + x, sky = 0.04 + 0.25 * x / W + 0.1 * y / H;
            const star = (x % 23 === 11 && y % 19 === 9) ? 0.08 + 0.3 * rnd() : 0;
            for (let c = 0; c < 3; c++)
                g2[c * plane + i] = sky * lp[c] * 3 + (rnd() - 0.5) * 0.004 + star * resp[c];
        }
        const wb2 = P.autoWhiteBalance({ px: g2, w: W, h: H, ch: 3 });
        near(wb2 ? wb2[0] : 0, 2.0, 0.1, 'red gain is right over a strong gradient');
        near(wb2 ? wb2[2] : 0, 1.25, 0.06, 'blue gain is right over a strong gradient');
    }
    // Without stars to measure, it leaves the balance alone.
    const flat = new Float32Array(300).fill(0.1);
    const flatImg = { px: flat, w: 100, h: 1, ch: 3 };
    eq(P.autoWhiteBalance(flatImg), null, 'too few stars gives no balance');
    const fp = P.colourParams(flatImg, 'auto');
    eq([fp.gain, fp.balanced], [[1, 1, 1], false], 'and the colour step then counts as not balanced');
}

console.log('stretch');
{
    const n = 20000, px = new Float32Array(n);
    let seed = 1;
    const rnd = () => ((seed = (seed * 16807) % 2147483647) / 2147483647);
    for (let i = 0; i < n; i++) px[i] = 0.05 + (rnd() - 0.5) * 0.01;
    const img = { px, w: n, h: 1, ch: 1 };
    const prm = P.stretchParams(img, { targetBg: 0.25, shadowsSigma: 2.8 });
    const st = P.channelStats(img)[0];
    const v = new Float64Array([st.median]);
    P.stretchKernel(prm)(v, 1);
    near(v[0], 0.25, 1e-3, 'the median lands on the target background');
    near(P.mtf(0.3, 0.3), 0.5, 1e-12, 'MTF puts the midtone on 0.5');
}

console.log('adjust');
{
    const k = P.adjustKernel({ exposure: 0, contrast: 0, highlights: 0, shadows: 0, black: 0, white: 1, vibrance: 0, saturation: 0 });
    const v = new Float64Array([0.2, 0.5, 0.8]);
    k(v, 3);
    near(v[0], 0.2, 1e-3, 'defaults leave R alone');
    near(v[2], 0.8, 1e-3, 'defaults leave B alone');
    const lut = P.adjustLut({ black: 0.1, white: 0.9 });
    near(lut[Math.round(0.1 * 4096)], 0, 1e-3, 'black point maps to 0');
    near(lut[Math.round(0.9 * 4096)], 1, 1e-3, 'white point maps to 1');
}

console.log('16-bit TIFF');
{
    // 2x1 RGB, planar: R = (1, 4), G = (2, 5), B = (3, 6).
    const rgb = { px: new Uint16Array([1, 4, 2, 5, 3, 6]), w: 2, h: 1, ch: 3 };
    const buf = await P.tiff16(rgb).arrayBuffer();
    const dv = new DataView(buf);
    eq([dv.getUint8(0), dv.getUint8(1), dv.getUint16(2, true)], [0x49, 0x49, 42], 'little-endian header');
    const pix = [];
    for (let i = 0; i < 6; i++) pix.push(dv.getUint16(8 + i * 2, true));
    eq(pix, [1, 2, 3, 4, 5, 6], 'samples interleaved R, G, B');
    const ifd = dv.getUint32(4, true), n = dv.getUint16(ifd, true);
    const tags = {};
    for (let i = 0; i < n; i++) {
        const o = ifd + 2 + i * 12, t = dv.getUint16(o, true), type = dv.getUint16(o + 2, true), cnt = dv.getUint32(o + 4, true);
        tags[t] = type === 3 && cnt === 1 ? dv.getUint16(o + 8, true) : dv.getUint32(o + 8, true);
    }
    eq([tags[256], tags[257], tags[277], tags[262], tags[284]], [2, 1, 3, 2, 1], 'size, 3 samples, RGB, interleaved');
    eq(dv.getUint16(tags[258], true), 16, '16 bits per sample');
}

console.log(fails ? `\n${fails} failure(s)` : '\nall passed');
process.exit(fails ? 1 : 0);
