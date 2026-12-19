/*!
 * avatomo v0.1.0 — reproducible, blobby, living SVG avatars.
 * MIT License.
 *
 * Works as a plain <script> (window.Avatomo), as a CommonJS module, and in
 * Node for static rendering (toSVG needs no DOM).
 */
(function (root, factory) {
  if (typeof module === 'object' && module.exports) module.exports = factory();
  else root.Avatomo = factory();
})(typeof globalThis !== 'undefined' ? globalThis : this, function () {
  'use strict';

  const VERSION = '0.1.0';
  const TAU = Math.PI * 2;
  // Canvas: 200 × 200 view box, body centred slightly low to leave headroom.
  const CX = 100, CY = 112, R = 60;

  // ───────────────────────────────────────────── helpers
  const clamp = (v, a, b) => (v < a ? a : v > b ? b : v);
  const lerp = (a, b, t) => a + (b - a) * t;
  const smooth = (e0, e1, x) => { const t = clamp((x - e0) / (e1 - e0), 0, 1); return t * t * (3 - 2 * t); };
  const n = (v) => Math.round(v * 100) / 100;
  const n3 = (v) => Math.round(v * 1000) / 1000;
  const esc = (s) => String(s).replace(/[&<>"]/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' })[c]);
  const now = () => (typeof performance !== 'undefined' ? performance.now() : Date.now());

  function hex(h, s, l) {
    h = ((h % 360) + 360) % 360; s = clamp(s, 0, 100) / 100; l = clamp(l, 0, 100) / 100;
    const a = s * Math.min(l, 1 - l);
    const f = (k0) => { const k = (k0 + h / 30) % 12; return l - a * Math.max(-1, Math.min(k - 3, 9 - k, 1)); };
    const to = (x) => Math.round(x * 255).toString(16).padStart(2, '0');
    return '#' + to(f(0)) + to(f(8)) + to(f(4));
  }

  // ───────────────────────────────────────────── seeded randomness
  // cyrb53-style string hash → 32 bit, then mulberry32. Same seed, same numbers,
  // on every platform.
  function hash(str) {
    let h1 = 0xdeadbeef, h2 = 0x41c6ce57;
    for (let i = 0; i < str.length; i++) {
      const ch = str.charCodeAt(i);
      h1 = Math.imul(h1 ^ ch, 2654435761);
      h2 = Math.imul(h2 ^ ch, 1597334677);
    }
    h1 = Math.imul(h1 ^ (h1 >>> 16), 2246822507) ^ Math.imul(h2 ^ (h2 >>> 13), 3266489909);
    h2 = Math.imul(h2 ^ (h2 >>> 16), 2246822507) ^ Math.imul(h1 ^ (h1 >>> 13), 3266489909);
    return (h1 ^ h2) >>> 0;
  }

  function rng(seed) {
    let a = hash(seed);
    const next = () => {
      a = (a + 0x6d2b79f5) | 0;
      let t = Math.imul(a ^ (a >>> 15), 1 | a);
      t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
      return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
    };
    return {
      next,
      range: (lo, hi) => lo + (hi - lo) * next(),
      int: (lo, hi) => Math.floor(lo + (hi - lo + 1) * next()),
      pick: (arr) => arr[Math.floor(next() * arr.length)],
      chance: (p) => next() < p,
      weighted(list) {
        let tot = 0; for (const [, w] of list) tot += w;
        let r = next() * tot;
        for (const [v, w] of list) if ((r -= w) < 0) return v;
        return list[list.length - 1][0];
      },
    };
  }

  // ───────────────────────────────────────────── traits (the reproducible part)
  const SHAPE_FAMILIES = [
    { name: 'round', weight: 3, count: [6, 8], amp: [0.03, 0.085], taper: [-0.04, 0.1], aspect: [0.92, 1.1], flat: [0.8, 0.93] },
    { name: 'gumdrop', weight: 2, count: [6, 8], amp: [0.03, 0.07], taper: [0.15, 0.25], aspect: [0.94, 1.08], flat: [0.76, 0.85] },
    { name: 'bean', weight: 2, count: [7, 8], amp: [0.03, 0.07], taper: [0, 0.1], aspect: [1.2, 1.34], flat: [0.82, 0.9] },
    { name: 'tall', weight: 2, count: [7, 8], amp: [0.03, 0.06], taper: [-0.02, 0.08], aspect: [0.74, 0.85], flat: [0.84, 0.92], square: [2.2, 2.7] },
    { name: 'boxy', weight: 2, count: [8, 8], amp: [0.01, 0.035], taper: [-0.03, 0.06], aspect: [0.96, 1.18], flat: [0.9, 0.97], square: [2.8, 3.6], jitter: 0.03, skew: 0.4 },
    { name: 'peak', weight: 1.5, count: [7, 8], amp: [0.03, 0.06], taper: [0.06, 0.16], aspect: [0.92, 1.04], flat: [0.82, 0.9], peak: [1.14, 1.24] },
    { name: 'lumpy', weight: 1.5, count: [7, 9], amp: [0.1, 0.16], taper: [-0.03, 0.1], aspect: [0.95, 1.15], flat: [0.8, 0.9] },
  ];

  const HAIR_STYLES = [
    ['none', 3], ['tuft', 2], ['curl', 1.6], ['spikes', 1.6], ['bun', 1.6], ['buns', 1.2],
    ['mohawk', 1.5], ['quiff', 1.6], ['fringe', 1.4], ['sidepart', 1.2],
    ['messy', 1.8], ['ponytail', 1.5], ['buzz', 1.2], ['pigtails', 1.3],
    ['bedhead', 1.7], ['flame', 1.5], ['wavy', 1.4],
    ['afro', 1.3], ['bowl', 1.2], ['bob', 1.4], ['long', 1.2],
  ];
  // where each style lives: on the crown, at the sides, behind the head, or over the forehead
  const CROWN_HAIR = ['tuft', 'curl', 'spikes', 'bun', 'mohawk', 'quiff', 'messy', 'ponytail', 'bedhead', 'flame', 'wavy'];
  const SIDE_HAIR = ['buns', 'pigtails'];
  const BACK_HAIR = ['afro', 'bob', 'long'];
  const FRONT_HAIR = ['fringe', 'sidepart', 'bowl', 'buzz', 'bob', 'long'];

  const HUES = [4, 16, 28, 42, 52, 88, 132, 158, 176, 194, 210, 228, 250, 270, 290, 314, 334, 350];

  /**
   * Derive every visual trait from a seed. Each trait group draws from its own
   * stream, so adding traits later will not reshuffle existing faces.
   */
  function traits(seed) {
    seed = String(seed == null ? '' : seed);
    const C = rng(seed + '/color'), S = rng(seed + '/shape'), F = rng(seed + '/face');
    const A = rng(seed + '/accessory'), M = rng(seed + '/motion'), Hr = rng(seed + '/hair');

    // colour
    const hue = (C.pick(HUES) + C.range(-7, 7) + 360) % 360;
    const yellowish = hue >= 38 && hue <= 70;
    const sat = yellowish ? C.range(82, 94) : C.range(62, 82);
    const lig = yellowish ? C.range(60, 66) : C.range(60, 68);
    const accentHue = hue + C.pick([40, 120, 150, 180, 210, 320]);
    const reddish = hue < 25 || hue > 335;
    const colors = {
      base: hex(hue, sat, lig),
      light: hex(hue - 6, sat - 2, Math.min(lig + 17, 91)),
      dark: hex(hue + 14, Math.min(sat + 8, 96), lig - 20),
      shade: hex(hue + 24, Math.min(sat + 10, 96), lig - 36),
      ink: hex(hue + 10, 40, 16),
      cheek: hex(reddish ? 338 : 354, 90, reddish ? 82 : 72),
      accent: hex(accentHue, 80, 62),
      accentLight: hex(accentHue - 6, 85, 80),
      accentDark: hex(accentHue + 12, 70, 42),
      alert: reddish ? hex(hue + 10, 40, 16) : hex(6, 86, 58),
      heart: hex(350, 88, 64),
    };

    // body shape: a closed Catmull-Rom blob through n jittered points.
    // A family sets the silhouette; the seed then varies it within that family.
    const family = S.weighted(SHAPE_FAMILIES.map((f) => [f.name, f.weight]));
    const fam = SHAPE_FAMILIES.find((f) => f.name === family);
    const between = ([lo, hi]) => S.range(lo, hi);
    const count = S.int(fam.count[0], fam.count[1]);
    const amp = between(fam.amp);
    const jitter = fam.jitter == null ? 0.14 : fam.jitter;
    const peak = fam.peak ? between(fam.peak) : 1;
    const pts = [];
    for (let i = 0; i < count; i++) {
      const nextToCrown = i === 1 || i === count - 1;
      pts.push({
        a: -Math.PI / 2 + (i * TAU) / count + (i ? S.range(-jitter, jitter) : 0),
        // point 0 is the crown, accessories hang off it
        k: i ? (1 + S.range(-amp, amp)) * (nextToCrown && peak > 1 ? 0.96 : 1) : peak,
        ph: S.range(0, TAU),
        sp: S.range(0.7, 1.4),
      });
    }
    // tension that makes a regular n-gon come out (nearly) circular
    const tension = ((4 / 3) * Math.tan(Math.PI / (2 * count))) / ((2 * Math.sin(TAU / count)) / 6);
    const square = fam.square ? between(fam.square) : 2;
    const shape = {
      family, count, pts, tension,
      taper: between(fam.taper), // > 0: wider at the bottom
      aspect: between(fam.aspect), // width / height
      flat: between(fam.flat), // where the bottom starts to sit flat
      square, // superellipse exponent: 2 = round, higher = boxier
      scale: square > 2 ? 0.94 : 1, // boxy corners stick out, so shrink a bit
      skew: S.range(-0.09, 0.09) * (fam.skew == null ? 1 : fam.skew), // leans the top sideways
    };

    // face
    const cyclops = F.chance(0.08);
    const eyeW = cyclops ? F.range(9, 11.5) : F.range(5.2, 7.6);
    const eyeRatio = F.range(1.0, 1.45);
    const face = {
      cyclops,
      eyeW, eyeRatio,
      eyeGap: F.range(15, 22),
      faceY: F.range(-9, 1),
      mouthY: eyeW * eyeRatio + F.range(7, 12),
      mouthW: F.range(6, 11),
      smile: F.range(0.3, 0.75),
      mouthOpen: F.chance(0.28) ? F.range(0.18, 0.3) : 0,
      blush: F.chance(0.65) ? F.range(0.4, 0.7) : 0.12,
    };

    const accessory = A.weighted([['none', 5], ['antenna', 3], ['ears', 2]]);
    const accP = {
      len: A.range(15, 23), ball: A.range(4, 5.6), earR: A.range(11, 15),
      earA: A.range(0.6, 0.85), tilt: A.range(-10, 10),
    };

    // hair: styles that sit on the crown can't share it with an antenna
    const crownTaken = accessory === 'antenna';
    const hairStyles = HAIR_STYLES.filter(([name]) =>
      !(crownTaken && CROWN_HAIR.includes(name)) &&
      !(accessory === 'ears' && (SIDE_HAIR.includes(name) || BACK_HAIR.includes(name))));
    const hair = Hr.weighted(hairStyles);
    let hairTone = Hr.weighted([['tone', 3], ['dark', 2], ['brown', 1.5], ['accent', 1.5], ['blonde', 1]]);
    if (hairTone === 'blonde' && yellowish) hairTone = 'tone';
    const [hh, hs, hl] = {
      tone: [hue + 14, Math.min(sat + 8, 96), lig - 24],
      dark: [hue + 10, 28, 22],
      brown: [24, 48, 34],
      accent: [accentHue, 72, 56],
      blonde: [44, 85, 68],
    }[hairTone];
    colors.hair = hex(hh, hs, hl);
    colors.hairLight = hex(hh - 6, hs, Math.min(hl + 16, 88));
    colors.hairDark = hex(hh + 8, hs, hl - 12);
    const hairP = {
      tone: hairTone,
      size: Hr.range(0.9, 1.15),
      flip: Hr.chance(0.5), // mirror asymmetric styles
      strands: Hr.int(2, 3),
      bumps: Hr.int(3, 5), // fringe scallops / mohawk tufts
      depth: Hr.range(0.22, 0.3), // how far a fringe reaches down the head
      bunA: Hr.range(0.62, 0.82),
      pigA: Hr.range(0.95, 1.2), // pigtails sit lower on the sides
      part: Hr.range(-0.25, 0.25), // where a bob / long hair parts
      strandList: [],
    };
    // every seed gets its own strand layout for the upward, messy styles
    const nStrands = Hr.int(5, 8);
    for (let i = 0; i < nStrands; i++) {
      const x = lerp(-1, 1, (i + 0.5) / nStrands) + Hr.range(-0.12, 0.12);
      hairP.strandList.push({
        x: n(x * 12), // root position across the crown
        ang: n(x * 25 + Hr.range(-18, 18)), // degrees from straight up; leans outward at the edges
        len: n(Hr.range(10, 19) * (1 - Math.abs(x) * 0.25)), // longest in the middle
        bend: n(Hr.range(-0.7, 0.7)),
        w: n(Hr.range(2.6, 3.8)),
      });
    }

    const motion = {
      blink: M.range(2.4, 5.5), // seconds between blinks
      energy: M.range(0.82, 1.22), // overall tempo
      curiosity: M.range(0.3, 0.8), // how often an idle avatar glances at the cursor
      wobble: M.range(0.8, 1.2), // how liquid the body is
    };

    return { seed, version: VERSION, hue: n(hue), colors, shape, face, accessory, accP, hair, hairP, motion };
  }

  // ───────────────────────────────────────────── geometry
  // base radius of the silhouette at angle a (before per-point jitter)
  function baseRadius(S, a) {
    let r = R * (S.scale || 1) * (1 + S.taper * Math.sin(a));
    const p = S.square || 2;
    if (p > 2) r /= Math.pow(Math.pow(Math.abs(Math.cos(a)), p) + Math.pow(Math.abs(Math.sin(a)), p), 1 / p);
    return r;
  }

  function placePoint(S, a, r) {
    const sq = Math.sqrt(S.aspect);
    let y = CY + (Math.sin(a) * r) / sq;
    const x = CX + Math.cos(a) * r * sq + (S.skew || 0) * (CY - y);
    const ground = CY + R * S.flat;
    if (y > ground) y = ground + (y - ground) * 0.3; // sit on the floor
    return [x, y];
  }

  function blobPoints(T, t, wob) {
    const S = T.shape, out = [];
    for (const p of S.pts) {
      const r = baseRadius(S, p.a) * p.k * (1 + wob * Math.sin(t * p.sp * 1.6 + p.ph));
      out.push(placePoint(S, p.a, r));
    }
    return out;
  }

  function blobPath(pts, tension) {
    const len = pts.length, k = tension / 6;
    let d = `M${n(pts[0][0])} ${n(pts[0][1])}`;
    for (let i = 0; i < len; i++) {
      const p0 = pts[(i - 1 + len) % len], p1 = pts[i], p2 = pts[(i + 1) % len], p3 = pts[(i + 2) % len];
      d += `C${n(p1[0] + (p2[0] - p0[0]) * k)} ${n(p1[1] + (p2[1] - p0[1]) * k)} ` +
        `${n(p2[0] - (p3[0] - p1[0]) * k)} ${n(p2[1] - (p3[1] - p1[1]) * k)} ${n(p2[0])} ${n(p2[1])}`;
    }
    return d + 'Z';
  }

  const geomCache = new WeakMap();
  function geom(T) {
    let g = geomCache.get(T);
    if (g) return g;
    const pts = blobPoints(T, 0, 0);
    let top = Infinity, bottom = -Infinity, left = Infinity, right = -Infinity;
    for (const [x, y] of pts) { top = Math.min(top, y); bottom = Math.max(bottom, y); left = Math.min(left, x); right = Math.max(right, x); }
    const F = T.face;
    const eyes = F.cyclops ? [{ x: 0, y: -3, side: 0 }] : [{ x: -F.eyeGap, y: 0, side: -1 }, { x: F.eyeGap, y: 0, side: 1 }];
    const sides = (ang, inset) => [-1, 1].map((side) => {
      const a = -Math.PI / 2 + side * ang;
      const [x, y] = placePoint(T.shape, a, baseRadius(T.shape, a) * inset);
      return { side, x, y };
    });
    const ears = T.accessory === 'ears' ? sides(T.accP.earA, 0.84) : [];
    const buns = T.hair === 'buns' ? sides(T.hairP.bunA, 0.86) : T.hair === 'pigtails' ? sides(T.hairP.pigA, 0.9) : [];
    g = { top, bottom, halfW: (right - left) / 2, eyes, ears, buns };
    geomCache.set(T, g);
    return g;
  }

  // ───────────────────────────────────────────── moods & reactions
  const BASE_POSE = {
    eyeOpen: 1, eyeScale: 1, eyeHappy: 0, eyeCurve: 0,
    brow: 0, browTilt: 0, browY: 0,
    smile: 0, mouthOpen: 0, mouthW: 1, blush: 0,
    squash: 0, lean: 0, wobble: 1, breath: 1, breathRate: 1,
    zzz: 0, alertMark: 0, think: 0, hearts: 0,
    biasX: 0, biasY: 0, blinkMul: 1,
  };

  const MOODS = {
    neutral: {},
    happy: { eyeHappy: 0.9, smile: 1, mouthOpen: 0.3, blushAdd: 0.3, squash: -0.03, wobble: 1.3, breathRate: 1.4 },
    sad: { eyeOpen: 0.72, smile: -0.6, mouthOpen: 0, mouthW: 0.75, brow: 1, browTilt: 1, browY: 1, squash: 0.06, biasY: 0.45, wobble: 0.6, breathRate: 0.7, blinkMul: 0.7 },
    surprised: { eyeScale: 1.28, smile: 0, mouthOpen: 0.7, mouthW: 0.5, brow: 1, browY: -4, squash: -0.07 },
    alert: { eyeScale: 1.2, smile: -0.05, mouthOpen: 0.35, mouthW: 0.42, brow: 1, browY: -3, squash: -0.09, alertMark: 1, wobble: 0.7, blinkMul: 0.4 },
    sleep: { eyeOpen: 0, eyeCurve: 0.55, smile: 0.15, mouthOpen: 0.08, mouthW: 0.45, squash: 0.08, zzz: 1, biasY: 0.3, wobble: 0.5, breath: 2.4, breathRate: 0.42, blushAdd: 0.1, blinkMul: 0 },
    thinking: { eyeOpen: 0.88, smile: 0.05, mouthOpen: 0, mouthW: 0.5, brow: 0.8, browTilt: -0.35, think: 1, biasX: 0.55, biasY: -0.55, wobble: 0.8 },
    love: { eyeHappy: 0.95, smile: 1, mouthOpen: 0.2, blushAdd: 0.6, hearts: 1, wobble: 1.5, breathRate: 1.5, squash: -0.02 },
    focused: { eyeScale: 1.12, smile: 0.08, mouthOpen: 0, mouthW: 0.55, blinkMul: 0.15, wobble: 0.6 },
    grumpy: { eyeOpen: 0.48, smile: -0.35, mouthOpen: 0, mouthW: 0.7, brow: 1, browTilt: -1, browY: 2, squash: 0.04, wobble: 0.7 },
  };

  function moodTarget(T, mood) {
    const p = Object.assign({}, BASE_POSE, { smile: T.face.smile, mouthOpen: T.face.mouthOpen, blush: T.face.blush });
    const m = MOODS[mood] || {};
    for (const k in m) {
      if (k === 'blushAdd') p.blush = Math.min(1, p.blush + m[k]);
      else p[k] = m[k];
    }
    return p;
  }

  // One-shot reactions: additive offsets as a function of progress p ∈ [0, 1).
  const REACTIONS = {
    jump: { dur: 0.75, fn(p, o) {
      if (p < 0.18) o.squash += 0.14 * Math.sin((p / 0.18) * Math.PI / 2);
      else if (p < 0.78) { const q = (p - 0.18) / 0.6; o.lift -= 30 * Math.sin(q * Math.PI); o.squash -= 0.1 * Math.abs(Math.cos(q * Math.PI)); }
      else o.squash += 0.15 * Math.sin(((p - 0.78) / 0.22) * Math.PI);
      o.jelly += 1 - p;
    } },
    bounce: { dur: 0.8, fn(p, o) {
      const s = Math.abs(Math.sin(p * TAU));
      o.lift -= 12 * s * (1 - p * 0.5);
      o.squash += 0.07 * Math.pow(1 - s, 6) * (1 - p) - 0.05 * s;
      o.jelly += 0.6 * (1 - p);
    } },
    squish: { dur: 0.9, fn(p, o) { o.squash += 0.24 * Math.exp(-5 * p) * Math.cos(p * 18); o.jelly += 1.5 * (1 - p); } },
    shake: { dur: 0.8, fn(p, o) { const s = Math.sin(p * 6 * Math.PI) * (1 - p); o.lookX += 0.8 * s; o.lean += 5 * s; } },
    nod: { dur: 0.8, fn(p, o) { const s = Math.sin(p * 4 * Math.PI) * (1 - p); o.lookY += 0.7 * s; o.squash += 0.04 * s; } },
    wiggle: { dur: 0.9, fn(p, o) { o.lean += 9 * Math.sin(p * 5 * Math.PI) * (1 - p); o.squash += 0.04 * Math.sin(p * 10 * Math.PI) * (1 - p); o.jelly += 0.8 * (1 - p); } },
    tilt: { dur: 1.4, fn(p, o) { const e = Math.sin(p * Math.PI); o.lean += 9 * e; o.lookY -= 0.2 * e; o.lookX += 0.15 * e; } },
    shiver: { dur: 0.8, fn(p, o) { o.lean += 2.2 * Math.sin(p * 70) * (1 - p); o.squash += 0.03 * (1 - p); o.jelly += 0.5 * (1 - p); } },
    blink: { dur: 0.01, fn() {} },
  };

  // ───────────────────────────────────────────── frame: pose → attributes
  // Pure function. Used for both static rendering and every live frame, so the
  // two can never drift apart.
  const HEART = 'M0 2C-1 -2 -7 -2 -7 2.5C-7 6 -2 8.5 0 10C2 8.5 7 6 7 2.5C7 -2 1 -2 0 2Z';
  const TUFT = ['M0 8C0 -2 4 -8 9 -9', 'M-1 8C-3 0 -8 -4 -12 -3', 'M1 8C2 -2 0 -9 -4 -13'];

  function frame(T, P, t) {
    const g = geom(T), F = T.face, S = T.shape, o = {};
    const lx = clamp(P.lookX, -1.2, 1.2), ly = clamp(P.lookY, -1.2, 1.2);
    const pts = blobPoints(T, t, 0.022 * P.wobble * T.motion.wobble);
    o.body = { d: blobPath(pts, S.tension) };

    // whole character: lift, lean around the floor point, squash/stretch
    const gy = g.bottom, sy = 1 - P.squash, sx = 1 + P.squash * 0.8;
    o.char = { transform: `translate(0 ${n(P.lift)}) rotate(${n(P.lean)} ${CX} ${n(gy)}) translate(${CX} ${n(gy)}) scale(${n3(sx)} ${n3(sy)}) translate(${-CX} ${n(-gy)})` };
    const air = clamp(-P.lift / 45, 0, 1);
    o.shadow = { cx: n(CX + P.lean * 0.4), cy: n(gy + 3), rx: n(g.halfW * 0.85 * sx * (1 - air * 0.35)), ry: n(7 * (1 - air * 0.3)), opacity: n3(1 - air * 0.55) };

    // face
    o.face = { transform: `translate(${n(CX + lx * 13)} ${n(CY + F.faceY + ly * 9)}) scale(${n3(1 - Math.abs(lx) * 0.08)} ${n3(1 - Math.abs(ly) * 0.05)})` };
    const open = clamp(P.eyeOpen, 0, 1.3), happy = clamp(P.eyeHappy, 0, 1), o1 = Math.min(open, 1);
    const K = 4 / 3;
    g.eyes.forEach((e, i) => {
      const w = F.eyeW * P.eyeScale, h = w * F.eyeRatio;
      const ht = h * Math.max(0.12, open) * (1 + 0.12 * happy);
      // the lower lid stays put while the upper lid drops: half-open reads as sleepy/grumpy, not tiny
      const hb = lerp(h * Math.max(0.12, lerp(0.15, 1, smooth(0, 0.55, o1))), -h * 0.5, happy);
      const cv = P.eyeCurve * h;
      const cx = w * lerp(0.5, 1, smooth(0, 0.6, Math.max(o1, happy)));
      o['e' + i] = { d: `M${n(-w)} 0C${n(-cx)} ${n(-ht * K + cv)} ${n(cx)} ${n(-ht * K + cv)} ${n(w)} 0C${n(cx)} ${n(hb * K + cv)} ${n(-cx)} ${n(hb * K + cv)} ${n(-w)} 0Z` };
      o['eg' + i] = { transform: `translate(${n(e.x + lx * 1.5)} ${n(e.y + ly * 1.2)}) scale(${n3(1 + e.side * lx * 0.09)})` };
      // brows
      const by = -h * 1.05 - 5 + P.browY, bw = w * 0.95 + 1.5, tl = P.browTilt;
      let y1, y2, yc;
      if (e.side === 0) { y1 = y2 = by + tl * 1.5; yc = by - 2 - tl * 4; }
      else {
        const inner = -tl * 4.5, outer = tl * 2;
        y1 = by + (e.side < 0 ? outer : inner); y2 = by + (e.side < 0 ? inner : outer); yc = (y1 + y2) / 2 - 1.5;
      }
      o['br' + i] = { d: `M${n(-bw)} ${n(y1)}Q0 ${n(yc)} ${n(bw)} ${n(y2)}`, opacity: n3(clamp(P.brow, 0, 1)) };
    });

    const cg = F.cyclops ? F.eyeW + 9 : F.eyeGap + F.eyeW * 0.75;
    [-1, 1].forEach((side, i) => {
      o['ck' + i] = { cx: n(side * cg + lx), cy: n(F.eyeW * F.eyeRatio + 5 - happy * 1.5), opacity: n3(clamp(P.blush, 0, 1) * 0.55) };
    });

    // mouth: two cubic lips between shared corners
    const mw = Math.max(2.5, F.mouthW * P.mouthW), s = clamp(P.smile, -1, 1.2), mo = clamp(P.mouthOpen, 0, 1);
    const cy0 = -s * 3, up = s * 6 - mo * 8 * (1 - Math.max(s, 0)), lo = s * 6 + mo * 14;
    o.mouth = { d: `M${n(-mw)} ${n(cy0)}C${n(-mw * 0.55)} ${n(up)} ${n(mw * 0.55)} ${n(up)} ${n(mw)} ${n(cy0)}C${n(mw * 0.55)} ${n(lo)} ${n(-mw * 0.55)} ${n(lo)} ${n(-mw)} ${n(cy0)}Z` };
    o.mg = { transform: `translate(${n(lx * 2)} ${n(F.mouthY + ly * 1.5)})` };

    // accessories hang off the crown point, which wobbles with the body
    const crown = pts[0];
    if (T.accessory === 'antenna') {
      o.acc = { transform: `translate(${n(crown[0] + lx * 5)} ${n(crown[1] + 2 + ly * 2)}) rotate(${n(P.acc)})` };
    }
    g.ears.forEach((e, i) => {
      o['ear' + i] = { transform: `translate(${n(e.x + lx * 4)} ${n(e.y + ly * 2)}) rotate(${n(e.side * 18 + P.acc * 0.5)})` };
    });
    if (CROWN_HAIR.includes(T.hair)) {
      o.hair = { transform: `translate(${n(crown[0] + lx * 5)} ${n(crown[1] + 2 + ly * 2)}) rotate(${n(P.acc * 0.6)})` };
    }
    g.buns.forEach((b, i) => {
      o['bun' + i] = { transform: `translate(${n(b.x + lx * 4)} ${n(b.y + ly * 2)}) rotate(${n(P.acc * 0.4)})` };
    });
    if (BACK_HAIR.includes(T.hair)) o.hairBack = { transform: `translate(${n(lx * 3)} ${n(ly * 2)})` };
    if (FRONT_HAIR.includes(T.hair)) o.hairIn = { transform: `translate(${n(lx * 6)} ${n(ly * 3)})` };

    // overlays
    const ox = CX + g.halfW * 0.62, oy = g.top - 2;
    for (let i = 0; i < 3; i++) {
      const p = (t * 0.3 + i / 3) % 1, a = P.zzz;
      o['z' + i] = a < 0.01 ? { opacity: 0 } : {
        transform: `translate(${n(ox + p * 18 + Math.sin(p * TAU) * 3)} ${n(oy - p * 34)}) scale(${n3(0.55 + p * 0.65)})`,
        opacity: n3(a * Math.sin(Math.PI * p)),
      };
    }
    const am = P.alertMark;
    o.al = am < 0.01 ? { opacity: 0 } : {
      transform: `translate(${n(CX + g.halfW * 0.55)} ${n(g.top - 6)}) rotate(12) scale(${n3(am * (1 + 0.06 * Math.sin(t * 9)))})`,
      opacity: n3(smooth(0, 0.5, am)),
    };
    const dots = [[ox - 4, oy + 8, 1.8], [ox + 3, oy - 1, 2.5], [ox + 12, oy - 11, 3.4]];
    dots.forEach(([x, y, r], i) => {
      o['t' + i] = P.think < 0.01 ? { opacity: 0 } : {
        cx: n(x), cy: n(y), r: n(r * (0.6 + 0.4 * P.think)),
        opacity: n3(P.think * (0.35 + 0.65 * Math.max(0, Math.sin(t * 4.2 - i * 0.9)))),
      };
    });
    for (let i = 0; i < 3; i++) {
      const p = (t * 0.45 + i / 3) % 1, a = P.hearts;
      o['h' + i] = a < 0.01 ? { opacity: 0 } : {
        transform: `translate(${n(CX + (i - 1) * g.halfW * 0.55 + Math.sin(p * TAU + i * 2) * 5)} ${n(g.top + 14 - p * 44)}) scale(${n3(0.45 + p * 0.55)})`,
        opacity: n3(a * Math.sin(Math.PI * p)),
      };
    }
    return o;
  }

  // ───────────────────────────────────────────── hair
  // Crown styles are drawn in crown-local coordinates (y < 0 is up, the body
  // covers y > 0), behind the body so their roots disappear into the head.
  function hairBehind(T, g, u, at) {
    const C = T.colors, H = T.hairP, z = H.size, fill = `fill="url(${u}-hg)"`;
    const flip = H.flip ? ' transform="scale(-1 1)"' : '';
    const k = { tuft: 1.5, curl: 1.6, spikes: 1.25, bun: 1.25, mohawk: 1.35, quiff: 1.45, messy: 1.4, ponytail: 1.35, messy: 1.35, bedhead: 1.35, flame: 1.35, wavy: 1.35 }[T.hair] * z;
    const sc = (d) => `<g transform="scale(${n3(k)})"><g${flip}>${d}</g></g>`;
    let s = '';
    s += hairBack(T, g, u, at);
    g.buns.forEach((b, i) => {
      if (T.hair === 'buns') {
        const r = 14 * z;
        s += `<g${at('bun' + i)}><circle cy="${n(-r * 0.35)}" r="${n(r)}" ${fill}/></g>`;
      } else {
        // pigtail: a tail swinging outward-down, with a hair tie in the accent colour
        s += `<g${at('bun' + i)}><g transform="scale(${n3(b.side * z * 1.2)} ${n3(z * 1.2)})">` +
          `<ellipse cx="11" cy="8" rx="8" ry="12.5" transform="rotate(-30 11 8)" ${fill}/><ellipse cx="2" cy="-1" rx="3.4" ry="5.5" transform="rotate(-30 2 -1)" fill="${C.accent}"/></g></g>`;
      }
    });
    if (!CROWN_HAIR.includes(T.hair)) return s;
    let d = '';
    switch (T.hair) {
      case 'tuft':
        d = `<g fill="none" stroke="${C.hair}" stroke-width="3.4" stroke-linecap="round">` + TUFT.slice(0, H.strands).map((p) => `<path d="${p}"/>`).join('') + '</g>';
        break;
      case 'curl':
        d = `<path d="M0 8C0 -6 12 -13 15 -4C17 3 7 5 7 -1C7 -4 10 -5 11 -3" fill="none" stroke="${C.hair}" stroke-width="3.6" stroke-linecap="round"/>`;
        break;
      case 'spikes':
        d = `<path d="M-17 9L-13 -8L-5 4ZM-6 6L0 -15L6 6ZM5 4L13 -8L17 9Z" ${fill} stroke="${C.hair}" stroke-width="4" stroke-linejoin="round"/>`;
        break;
      case 'bun':
        d = `<circle cy="-7" r="11" ${fill}/><path d="M-9 1Q0 4 9 1" fill="none" stroke="${C.hairDark}" stroke-width="2.4" stroke-linecap="round"/>`;
        break;
      case 'mohawk': {
        const k = H.bumps;
        for (let i = 0; i < k; i++) {
          const x = (i - (k - 1) / 2) * 6.5;
          d += `<circle cx="${n(x)}" cy="${n(-10 + x * x * 0.05)}" r="${n(8 - Math.abs(x) * 0.12)}" ${fill}/>`;
        }
        break;
      }
      case 'quiff':
        d = `<path d="M-15 9C-17 -9 5 -20 21 -11C11 -12 3 -7 3 9Z" ${fill}/>`;
        break;
      case 'messy': case 'bedhead': case 'flame': case 'wavy':
        d = strandHair(T.hair, H.strandList, C, fill);
        break;
      case 'ponytail':
        // high ponytail that arcs over and falls down one side
        d = `<circle cy="4" r="10" ${fill}/><path d="M-3 -2C-6 -24 22 -34 32 -16C36 -8 35 4 32 13C28 2 20 -11 5 -1Z" ${fill}/>` +
          `<ellipse cy="-4" rx="5.5" ry="3.6" fill="${C.accent}"/>`;
        break;
    }
    return `<g${at('hair')}>${sc(d)}</g>`;
  }

  // Upward hair built from the seed's strand list. Roots start at y = 8, inside the head.
  function strandHair(style, strands, C, fill) {
    const rad = Math.PI / 180, out = [];
    const stroke = (w) => `fill="none" stroke="${C.hair}" stroke-width="${n(w)}" stroke-linecap="round" stroke-linejoin="round"`;
    const list = style === 'messy' ? strands.slice(0, 5) : strands;
    for (const st of list) {
      const spread = style === 'bedhead' ? 1.5 : 1;
      const a = st.ang * spread * rad, L = (st.len + 8) * (style === 'bedhead' ? 1.15 : style === 'flame' ? 1.25 : 1);
      const dx = Math.sin(a), dy = -Math.cos(a), px = Math.cos(a), py = Math.sin(a);
      const x0 = st.x, y0 = 8, x1 = x0 + dx * L, y1 = y0 + dy * L;
      if (style === 'flame') {
        // soft tapered flames: wide root, curved pointy tip
        const b = 6.5, cx = (x0 + x1) / 2 + px * st.bend * L * 0.3, cy = (y0 + y1) / 2 + py * st.bend * L * 0.3;
        out.push(`<path d="M${n(x0 - px * b)} ${n(y0 - py * b)}Q${n(cx - px * b * 0.6)} ${n(cy - py * b * 0.6)} ${n(x1)} ${n(y1)}` +
          `Q${n(cx + px * b * 0.6)} ${n(cy + py * b * 0.6)} ${n(x0 + px * b)} ${n(y0 + py * b)}Z" ${fill} stroke="${C.hair}" stroke-width="1.5" stroke-linejoin="round"/>`);
      } else if (style === 'wavy') {
        // two gentle S-waves up to the tip
        const amp = (2.5 + Math.abs(st.bend) * 3) * (st.bend < 0 ? -1 : 1);
        const q = (f, side) => [x0 + dx * L * f + px * amp * side, y0 + dy * L * f + py * amp * side];
        const [ax, ay] = q(0.25, 1), [bx, by] = q(0.5, 0), [cx2, cy2] = q(0.75, -1);
        out.push(`<path d="M${n(x0)} ${n(y0)}Q${n(ax)} ${n(ay)} ${n(bx)} ${n(by)}Q${n(cx2)} ${n(cy2)} ${n(x1)} ${n(y1)}" ${stroke(st.w)}/>`);
      } else {
        const cx = (x0 + x1) / 2 + px * st.bend * L * 0.35, cy = (y0 + y1) / 2 + py * st.bend * L * 0.35;
        out.push(`<path d="M${n(x0)} ${n(y0)}Q${n(cx)} ${n(cy)} ${n(x1)} ${n(y1)}" ${stroke(st.w)}/>`);
      }
    }
    return out.join('');
  }

  // Volume behind the head that shows around the silhouette: afro, bob, long hair.
  function hairBack(T, g, u, at) {
    if (!BACK_HAIR.includes(T.hair)) return '';
    const S = T.shape, H = T.hairP, fill = `fill="url(${u}-hg)"`;
    let d = '';
    if (T.hair === 'afro') {
      const k = H.bumps + 5, span = 1.3;
      for (let i = 0; i < k; i++) {
        const a = -Math.PI / 2 - span + (i * 2 * span) / (k - 1);
        const [x, y] = placePoint(S, a, baseRadius(S, a) * 0.98);
        d += `<circle cx="${n(x)}" cy="${n(y)}" r="${n((i % 2 ? 14 : 17) * H.size)}" ${fill}/>`;
      }
    } else {
      // a soft cap a little bigger than the head, reaching down the sides
      const span = T.hair === 'bob' ? 1.95 : 2.55, m = 9, pts = [];
      for (let i = 0; i <= m; i++) {
        const q = i / m, a = -Math.PI / 2 - span + q * 2 * span;
        const grow = 1.1 + 0.05 * Math.abs(q - 0.5) * 2 * (T.hair === 'long' ? 1.6 : 1);
        pts.push(placePoint(S, a, baseRadius(S, a) * grow * H.size ** 0.3));
      }
      pts.push([CX, CY + 8]);
      d = `<path d="${blobPath(pts, 1)}" ${fill}/>`;
    }
    return `<g${at('hairBack')}>${d}</g>`;
  }

  // Fringe styles sit on the face side of the head, clipped to the body.
  function hairFront(T, g, u, at) {
    if (!FRONT_HAIR.includes(T.hair)) return '';
    const H = T.hairP, hw = g.halfW, L = CX - hw - 14, Rt = CX + hw + 14;
    const fy = g.top + (g.bottom - g.top) * H.depth, top = g.top - 30;
    let d = `M${n(L)} ${n(top)}H${n(Rt)}`;
    if (T.hair === 'bob' || T.hair === 'long') {
      // curtain fringe parting off-centre
      const px = CX + H.part * hw;
      d += `V${n(fy + 22)}C${n(lerp(px, Rt, 0.55))} ${n(fy + 14)} ${n(px + 6)} ${n(fy - 4)} ${n(px)} ${n(fy - 12)}` +
        `C${n(px - 6)} ${n(fy - 4)} ${n(lerp(px, L, 0.55))} ${n(fy + 14)} ${n(L)} ${n(fy + 22)}Z`;
      return `<g${at('hairIn')}><path d="${d}" fill="url(${u}-hg)"/></g>`;
    }
    if (T.hair === 'buzz') {
      // short cropped cap with a soft, slightly arched hairline
      const by = g.top + (g.bottom - g.top) * 0.17;
      d += `V${n(by + 8)}Q${n(CX)} ${n(by - 8)} ${n(L)} ${n(by + 8)}Z`;
      return `<g${at('hairIn')}><path d="${d}" fill="url(${u}-hg)"/></g>`;
    }
    if (T.hair === 'bowl') {
      // straight-cut bowl: level across the brow, dropping at the temples
      const by = fy + 3, ix = hw * 0.62;
      d += `V${n(by + 30)}Q${n(CX + ix)} ${n(by + 2)} ${n(CX + ix - 8)} ${n(by)}H${n(CX - ix + 8)}Q${n(CX - ix)} ${n(by + 2)} ${n(L)} ${n(by + 30)}Z`;
      return `<g${at('hairIn')}><path d="${d}" fill="url(${u}-hg)"/></g>`;
    }
    if (T.hair === 'fringe') {
      const k = H.bumps, step = (Rt - L) / k;
      d += `V${n(fy)}`;
      for (let i = 0; i < k; i++) {
        const x0 = Rt - i * step;
        d += `Q${n(x0 - step / 2)} ${n(fy + 9)} ${n(x0 - step)} ${n(fy)}`;
      }
    } else {
      d += `V${n(fy + 10)}C${n(CX + hw * 0.2)} ${n(fy + 12)} ${n(CX - hw * 0.35)} ${n(fy - 4)} ${n(L)} ${n(fy - 16)}`;
    }
    d += 'Z';
    const flip = H.flip ? ` transform="translate(${CX * 2} 0) scale(-1 1)"` : '';
    return `<g${at('hairIn')}><path d="${d}" fill="url(${u}-hg)"${flip}/></g>`;
  }

  // ───────────────────────────────────────────── markup
  // ───────────────────────────────────────────── looks: shaded, flat, mono, outline
  const LOOKS = ['shaded', 'flat', 'mono', 'outline'];
  const LOOK_KEYS = ['look', 'color', 'paper', 'line', 'lineWidth'];
  function lookOf(o = {}) {
    const look = LOOKS.includes(o.look) ? o.look : 'shaded';
    const color = o.color || '#26222e';
    return {
      look, color,
      paper: o.paper || (look === 'mono' ? 'none' : '#ffffff'),
      line: o.line || (look === 'outline' ? color : null),
      lineWidth: o.lineWidth || (look === 'outline' ? 5 : 4.5),
    };
  }
  // Colours for one look. G holds gradient stops for fills; T.colors is what strokes and solid parts use.
  function paint(T, L) {
    const C = T.colors, three = (c) => [c, c, c];
    if (L.look === 'shaded' || L.look === 'flat') {
      const flat = L.look === 'flat';
      return {
        T, edge: !flat, face: C.ink, mark: C.ink, cheek: C.cheek, line: L.line, lw: L.lineWidth, knock: false,
        G: flat ? { bg: three(C.base), ag: three(C.accent), hg: three(C.hair) }
          : { bg: [C.light, C.base, C.dark], ag: [C.accentLight, C.accent, C.accentDark], hg: [C.hairLight, C.hair, C.hairDark] },
      };
    }
    const fg = L.color, pp = L.paper === 'none' ? null : L.paper, out = {};
    if (L.look === 'mono') {
      // one colour silhouette; the face is cut out (paper 'none') or drawn in the paper colour
      for (const k in C) out[k] = fg;
      return { T: Object.assign({}, T, { colors: out }), edge: false, face: pp || '#000', mark: fg, cheek: pp ? fg : '#fff',
        line: L.line, lw: L.lineWidth, knock: !pp, G: { bg: three(fg), ag: three(fg), hg: three(fg) } };
    }
    const fill = pp || '#ffffff';
    for (const k in C) out[k] = fill;
    ['hair', 'hairDark', 'dark', 'ink', 'alert', 'heart'].forEach((k) => { out[k] = fg; });
    return { T: Object.assign({}, T, { colors: out }), edge: false, face: fg, mark: fg, cheek: fill,
      line: fg, lw: L.lineWidth, knock: false, G: { bg: three(fill), ag: three(fill), hg: three(fill) } };
  }

  function markup(T0, id, P, t, label, look) {
    const K = paint(T0, look || lookOf()), T = K.T, G = K.G;
    const g = geom(T0), C = T.colors, F = frame(T0, P, t), A = T.accP;
    const at = (ref) => { let s = ` data-a="${ref}"`; const a = F[ref]; if (a) for (const k in a) s += ` ${k}="${a[k]}"`; return s; };
    const u = '#' + id;
    const ink = K.face;
    const stops = (c, o) => c.map((v, i) => `<stop offset="${o[i]}" stop-color="${v}"/>`).join('');

    let s = `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 200 200" overflow="visible" role="img" aria-label="${esc(label)}" class="avatomo">`;
    s += '<defs>';
    s += `<radialGradient id="${id}-bg" cx="38%" cy="30%" r="80%" fx="34%" fy="24%">${stops(G.bg, [0, '.5', 1])}</radialGradient>`;
    // edge shading: transparent in the middle, deepening toward the outline (strongest bottom-right)
    s += `<radialGradient id="${id}-ed" cx="44%" cy="40%" r="62%"><stop offset=".45" stop-color="${C.shade}" stop-opacity="0"/><stop offset=".8" stop-color="${C.shade}" stop-opacity=".22"/><stop offset="1" stop-color="${C.shade}" stop-opacity=".62"/></radialGradient>`;
    s += `<radialGradient id="${id}-gd"><stop offset="0" stop-color="#000" stop-opacity=".2"/><stop offset="1" stop-color="#000" stop-opacity="0"/></radialGradient>`;
    s += `<radialGradient id="${id}-ag" cx="35%" cy="30%" r="75%">${stops(G.ag, [0, '.55', 1])}</radialGradient>`;
    s += `<radialGradient id="${id}-hg" cx="35%" cy="28%" r="80%">${stops(G.hg, [0, '.55', 1])}</radialGradient>`;
    s += `<path id="${id}-body"${at('body')}/><clipPath id="${id}-bc"><use href="${u}-body"/></clipPath>`;
    g.eyes.forEach((e, i) => { s += `<path id="${id}-e${i}"${at('e' + i)}/>`; });
    s += `<path id="${id}-m"${at('mouth')}/>`;
    s += '</defs>';

    s += `<ellipse fill="url(${u}-gd)"${at('shadow')}/>`;
    s += `<g${at('char')}>`;
    const lineAttr = K.line ? ` stroke="${K.line}" stroke-width="${K.lw}" stroke-linejoin="round" stroke-linecap="round"` : '';
    s += K.knock ? `<g mask="url(${u}-mk)"${lineAttr}>` : `<g${lineAttr}>`;

    // accessories (behind the body)
    g.ears.forEach((e, i) => {
      const r = A.earR;
      s += `<g${at('ear' + i)}><ellipse cy="${n(-r * 0.3)}" rx="${n(r)}" ry="${n(r * 1.05)}" fill="url(${u}-bg)"/><ellipse cy="${n(-r * 0.4)}" rx="${n(r * 0.52)}" ry="${n(r * 0.6)}" fill="${C.cheek}" fill-opacity=".6"/></g>`;
    });
    if (T.accessory === 'antenna') {
      const L = A.len, b = A.ball;
      s += `<g${at('acc')}><path d="M0 8Q-2.5 ${n(-L * 0.5)} 0 ${n(-L)}" fill="none" stroke="${K.line || C.dark}" stroke-width="3" stroke-linecap="round"/>` +
        `<circle cy="${n(-L)}" r="${n(b)}" fill="url(${u}-ag)"/></g>`;
    }
    s += hairBehind(T, g, u, at);

    // body: base gradient plus darker edges for volume
    s += `<use href="${u}-body" fill="url(${u}-bg)"/>`;
    if (K.edge) s += `<use href="${u}-body" fill="url(${u}-ed)" stroke="none"/>`;
    const front = hairFront(T, g, u, at);
    if (front) s += `<g clip-path="url(${u}-bc)">${front}</g>`;
    // the clipped front hair covers the inner half of the outline, so draw it once more on top
    if (front && K.line) s += `<use href="${u}-body" fill="none"/>`;
    s += '</g>';

    // face (inside a mask when the face is cut out of a one-colour silhouette)
    let face = `<g${at('face')}>`;
    face += `<ellipse rx="6" ry="3.6" fill="${K.cheek}"${at('ck0')}/><ellipse rx="6" ry="3.6" fill="${K.cheek}"${at('ck1')}/>`;
    g.eyes.forEach((e, i) => {
      face += `<g${at('eg' + i)}><use href="${u}-e${i}" fill="${ink}" stroke="${ink}" stroke-width="2.2" stroke-linejoin="round" stroke-linecap="round"/>`;
      face += `<path fill="none" stroke="${ink}" stroke-width="2.6" stroke-linecap="round"${at('br' + i)}/></g>`;
    });
    face += `<g${at('mg')}><use href="${u}-m" fill="${ink}" stroke="${ink}" stroke-width="2.6" stroke-linejoin="round"/></g>`;
    face += '</g>';
    if (K.knock) s += `<mask id="${id}-mk" maskUnits="userSpaceOnUse" x="-300" y="-300" width="800" height="800"><rect x="-300" y="-300" width="800" height="800" fill="#fff"/>${face}</mask>`;
    else s += face;

    // overlays: zzz, alert mark, thought dots, hearts
    for (let i = 0; i < 3; i++) s += `<g${at('z' + i)}><path d="M-4 -4h8l-8 8h8" fill="none" stroke="${K.mark}" stroke-width="2.4" stroke-linecap="round" stroke-linejoin="round"/></g>`;
    s += `<g${at('al')}><path d="M-2.9 -17a2.9 2.9 0 0 1 5.8 0l-1.2 11.5a1.7 1.7 0 0 1 -3.4 0z" fill="${C.alert}"/><circle cy="1.6" r="2.8" fill="${C.alert}"/></g>`;
    for (let i = 0; i < 3; i++) s += `<circle fill="${K.mark}"${at('t' + i)}/>`;
    for (let i = 0; i < 3; i++) s += `<g${at('h' + i)}><path d="${HEART}" fill="${C.heart}"/></g>`;
    s += '</g></svg>';
    return s;
  }

  function staticPose(T, mood, o) {
    const P = moodTarget(T, mood);
    P.lookX = (o.lookX || 0) + P.biasX;
    P.lookY = (o.lookY || 0) + P.biasY;
    P.lift = 0;
    P.acc = T.accP.tilt;
    return P;
  }

  /**
   * Render a static SVG string. Works without a DOM (Node, SSR, build scripts).
   * Options: mood, lookX/lookY (-1..1), size (px), ground (false hides the floor shadow), time,
   * and the look options: look ('shaded' | 'flat' | 'mono' | 'outline'), color, paper, line, lineWidth.
   */
  function toSVG(seed, o = {}) {
    const T = seed && typeof seed === 'object' && seed.shape ? seed : traits(seed);
    const mood = o.mood || 'neutral', L = lookOf(o);
    const id = 'avs' + hash([T.seed, mood, o.lookX || 0, o.lookY || 0, L.look, L.color, L.paper, L.line, L.lineWidth].join('/')).toString(36);
    let svg = markup(T, id, staticPose(T, mood, o), o.time == null ? 1.3 : o.time, T.seed, L);
    if (o.ground === false) svg = svg.replace(/<ellipse fill="url\(#[\w-]+-gd\)"[^>]*\/>/, '');
    if (o.size) svg = svg.replace('<svg ', `<svg width="${o.size}" height="${o.size}" `);
    return svg;
  }

  const toDataURI = (seed, o) => 'data:image/svg+xml;charset=utf-8,' + encodeURIComponent(toSVG(seed, o));

  // ───────────────────────────────────────────── shared runtime (browser only)
  const pointer = { x: 0, y: 0, active: false };
  const activity = { last: 0 };
  const loop = { set: new Set(), raf: 0, last: 0 };
  let globalsReady = false, reducedMQ = null;

  function initGlobals() {
    if (globalsReady || typeof window === 'undefined') return;
    globalsReady = true;
    activity.last = now();
    const mark = () => { activity.last = now(); };
    const move = (e) => { pointer.x = e.clientX; pointer.y = e.clientY; pointer.active = true; mark(); };
    window.addEventListener('pointermove', move, { passive: true });
    window.addEventListener('pointerdown', move, { passive: true });
    window.addEventListener('pointerout', (e) => { if (!e.relatedTarget) pointer.active = false; });
    window.addEventListener('blur', () => { pointer.active = false; });
    ['keydown', 'wheel', 'touchstart', 'scroll'].forEach((ev) => window.addEventListener(ev, mark, { passive: true }));
    if (window.matchMedia) reducedMQ = window.matchMedia('(prefers-reduced-motion: reduce)');
  }

  function tick(ts) {
    const dt = Math.min(0.05, Math.max(0.001, (ts - loop.last) / 1000));
    loop.last = ts;
    // read every position first, then write: interleaving them would force a layout per avatar
    for (const a of loop.set) if (a._visible && a.svg) a._rect = a.svg.getBoundingClientRect();
    for (const a of loop.set) if (a._visible) a._update(dt, ts);
    for (const a of loop.set) a._rect = null;
    loop.raf = loop.set.size ? requestAnimationFrame(tick) : 0;
  }
  function addToLoop(a) {
    loop.set.add(a);
    if (!loop.raf) { loop.last = now(); loop.raf = requestAnimationFrame(tick); }
  }

  // ───────────────────────────────────────────── live avatar
  let uid = 0;
  const STATES = ['idle', 'follow', 'stare', 'alert', 'sleep'];

  class Avatar {
    /**
     * @param {Element|string} target  element (or selector) to render into; its content is replaced
     * @param {object} [opts]
     *   seed         any string; the same seed always gives the same avatar
     *   mood         initial mood (see Avatomo.moods)
     *   gaze         'wander' | 'pointer' | 'viewer' | 'none' | Element | Avatar | {x, y}
     *   interactive  react to hover and clicks (default true)
     *   sleepAfter   ms without user activity before dozing off (0 = never)
     *   size         px; default fills the target element
     *   look         'shaded' (default) | 'flat' | 'mono' | 'outline'; with color, paper, line, lineWidth
     */
    constructor(target, opts = {}) {
      if (typeof target === 'string') target = document.querySelector(target);
      if (!target) throw new Error('avatomo: target element not found');
      this.el = target;
      this.opts = Object.assign({ seed: 'avatomo', mood: 'neutral', gaze: 'wander', interactive: true, sleepAfter: 0, size: null }, opts);
      this.id = 'avt' + (++uid) + '-' + Math.random().toString(36).slice(2, 6);
      this._handlers = {};
      this._reactions = [];
      this._mood = MOODS[this.opts.mood] ? this.opts.mood : 'neutral';
      this._gaze = this.opts.gaze;
      this._state = null;
      this.look = { x: 0, y: 0, vx: 0, vy: 0 };
      this._wander = { x: 0, y: 0, next: 0 };
      this._blink = { start: -1, next: now() + 800, doubled: false };
      this._off = { lift: 0, squash: 0, lean: 0, lookX: 0, lookY: 0, jelly: 0 };
      this._jelly = 0;
      this._bp = Math.random() * TAU;
      this.t = Math.random() * 100;
      this._talkUntil = 0;
      this._pokes = [];
      this._visible = true;
      initGlobals();
      this._build();
      if (typeof IntersectionObserver !== 'undefined') {
        this._io = new IntersectionObserver((es) => { for (const e of es) this._visible = e.isIntersecting; });
        this._io.observe(this.el);
      }
      addToLoop(this);
    }

    // ── getters
    get seed() { return this.opts.seed; }
    get mood() { return this._mood; }
    get gaze() { return this._gaze; }
    get state() { return this._state; }
    get asleep() { return !!this._asleep; }

    // ── public API
    setSeed(seed) { this.opts.seed = seed; this._build(); return this; }
    /** Change the rendering look: { look, color, paper, line, lineWidth } (see toSVG). */
    setLook(o) { LOOK_KEYS.forEach((k) => { if (k in o) this.opts[k] = o[k]; }); this._build(); return this; }

    setMood(mood) {
      if (!MOODS[mood]) throw new Error(`avatomo: unknown mood "${mood}"`);
      if (mood !== this._mood) { this._mood = mood; this._emit('mood', mood); }
      this._emote = null;
      return this;
    }

    setGaze(gaze) { this._gaze = gaze === 'stare' ? 'viewer' : gaze; this._wander.next = 0; return this; }

    /** Update several options at once: { seed, mood, gaze, sleepAfter, interactive }. */
    set(o = {}) {
      if (o.seed != null && o.seed !== this.opts.seed) this.setSeed(o.seed);
      if (o.mood) this.setMood(o.mood);
      if (o.gaze) this.setGaze(o.gaze);
      if (o.sleepAfter != null) this.opts.sleepAfter = o.sleepAfter;
      if (o.interactive != null) this.opts.interactive = o.interactive;
      if (LOOK_KEYS.some((k) => k in o)) this.setLook(o);
      return this;
    }

    /**
     * Behaviour presets:
     *   idle    neutral, eyes wander, glances at the cursor now and then
     *   follow  tracks the mouse cursor
     *   stare   locks eyes on the viewer, or on `target` (Element / Avatar / {x,y})
     *   alert   jumps, wide eyes, "!" and watches the cursor
     *   sleep   dozes with z's until poked
     * Any mood or reaction name also works here.
     */
    setState(name, target) {
      switch (name) {
        case 'idle': this.setMood('neutral').setGaze('wander'); break;
        case 'follow': this.setMood('neutral').setGaze('pointer'); break;
        case 'stare': this.setMood('focused').setGaze(target || 'viewer'); break;
        case 'alert': this.setMood('alert').setGaze(target || 'pointer'); this.react('jump'); break;
        case 'sleep': this.setMood('sleep').setGaze('none'); break;
        default:
          if (MOODS[name]) { this.setMood(name); return this; }
          if (REACTIONS[name]) { this.react(name); return this; }
          throw new Error(`avatomo: unknown state "${name}"`);
      }
      this._asleep = false;
      this._state = name;
      this._emit('state', name);
      return this;
    }

    /** One-shot animation: jump, bounce, squish, shake, nod, wiggle, tilt, shiver, blink. */
    react(name, amp = 1) {
      const r = REACTIONS[name];
      if (!r) throw new Error(`avatomo: unknown reaction "${name}"`);
      if (name === 'blink') this._blink.next = 0;
      else this._reactions.push({ name, start: now(), dur: r.dur, amp: this._reduced() ? amp * 0.4 : amp });
      this._emit('react', name);
      return this;
    }

    /** Show a mood briefly, then return to the current one. */
    emote(mood, ms = 1200) {
      if (!MOODS[mood]) throw new Error(`avatomo: unknown mood "${mood}"`);
      this._emote = { mood, until: now() + ms };
      return this;
    }

    /** Animate the mouth: talk(true) until talk(false), or talk(ms). */
    talk(arg = true) {
      this._talkUntil = arg === true ? Infinity : arg === false ? 0 : now() + Number(arg);
      return this;
    }

    /** Talk for roughly as long as it takes to say `text`. */
    say(text) { return this.talk(clamp(String(text).length * 55, 500, 9000)); }

    /** Same as a click: a squish and a giggle (or grumpiness if overdone). */
    poke() {
      const t = now();
      this._emit('poke');
      if (this._asleep) { this._wake(); return this; }
      if (this._mood === 'sleep' && !this._emote) { this.react('jump'); this.emote('alert', 1400); return this; }
      this._pokes = this._pokes.filter((p) => t - p < 2500); this._pokes.push(t);
      if (this._pokes.length >= 5) { this.react('shake'); this.emote('grumpy', 1800); this._pokes = []; }
      else { this.react('squish'); this.emote('happy', 900); }
      return this;
    }

    on(ev, fn) { (this._handlers[ev] || (this._handlers[ev] = [])).push(fn); return this; }
    off(ev, fn) { const h = this._handlers[ev]; if (h) this._handlers[ev] = fn ? h.filter((f) => f !== fn) : []; return this; }

    /** Static SVG of this avatar in its current mood. */
    toSVG(o = {}) { return toSVG(this.traits, Object.assign({ mood: this._mood }, this.lookOptions, o)); }

    /** The current look options: { look, color, paper, line, lineWidth }. */
    get lookOptions() {
      const out = {};
      LOOK_KEYS.forEach((k) => { if (this.opts[k] != null) out[k] = this.opts[k]; });
      return out;
    }

    destroy() {
      loop.set.delete(this);
      if (this._io) this._io.disconnect();
      this._unbind && this._unbind();
      this.el.innerHTML = '';
      this._handlers = {};
    }

    // ── internals
    _emit(ev, data) { (this._handlers[ev] || []).forEach((f) => f(data, this)); }
    _reduced() { return !!(reducedMQ && reducedMQ.matches); }

    _target(mood) {
      return this._tcache[mood] || (this._tcache[mood] = moodTarget(this.traits, mood));
    }

    _build() {
      const T = this.traits = traits(this.opts.seed);
      this._tcache = {};
      this.P = Object.assign({}, this._target(this._mood));
      this.R = Object.assign({}, this.P, { lookX: this.look.x, lookY: this.look.y, lift: 0, acc: T.accP.tilt });
      this._accSim = { ang: 0, v: 0, px: null, py: 0, pvx: 0, pvy: 0 };
      this._unbind && this._unbind();
      this.el.innerHTML = markup(T, this.id, this.R, this.t * T.motion.energy, this.opts.seed, lookOf(this.opts));
      const svg = this.svg = this.el.querySelector('svg');
      if (this.opts.size) { svg.setAttribute('width', this.opts.size); svg.setAttribute('height', this.opts.size); }
      else { svg.style.width = '100%'; svg.style.height = '100%'; }
      svg.style.display = 'block';
      svg.style.overflow = 'visible';
      svg.style.touchAction = 'manipulation';
      this.refs = {};
      svg.querySelectorAll('[data-a]').forEach((el) => { this.refs[el.getAttribute('data-a')] = el; });

      const enter = () => { if (this.opts.interactive) this._hover = true; };
      const leave = () => { this._hover = false; };
      const down = () => { if (this.opts.interactive) this.poke(); };
      svg.addEventListener('pointerenter', enter);
      svg.addEventListener('pointerleave', leave);
      svg.addEventListener('pointerdown', down);
      this._unbind = () => {
        svg.removeEventListener('pointerenter', enter);
        svg.removeEventListener('pointerleave', leave);
        svg.removeEventListener('pointerdown', down);
      };
    }

    _wake() {
      this._asleep = false;
      this.react('jump');
      this.emote('alert', 1000);
      this._emit('wake');
    }

    _fromPoint(x, y) {
      const r = this._rect || (this._rect = this.svg.getBoundingClientRect());
      if (!r.width) return [0, 0];
      const dx = x - (r.left + r.width * 0.5), dy = y - (r.top + r.height * 0.54);
      const d = Math.hypot(dx, dy), s = Math.max(30, r.width * 0.35);
      return [clamp((dx / (d + s)) * 1.1, -1, 1), clamp(dy / (d + s), -1, 1)];
    }

    _gazeTarget(t, mood) {
      if (mood === 'sleep') return [0, 0];
      let g = this._gaze;
      if (g === 'pointer') { if (pointer.active) return this._fromPoint(pointer.x, pointer.y); g = 'wander'; }
      if (g === 'wander') return this._wanderTarget(t);
      if (g === 'viewer' || g === 'center') return this._micro(t);
      if (!g || g === 'none') return [0, 0];
      const el = g instanceof Avatar ? (g === this ? null : g.svg) : g;
      if (el && el.getBoundingClientRect) {
        if (el === this.svg || el === this.el) return this._micro(t);
        const r = el.getBoundingClientRect();
        return this._fromPoint(r.left + r.width / 2, r.top + r.height * (g instanceof Avatar ? 0.54 : 0.5));
      }
      if (typeof g.x === 'number') return this._fromPoint(g.x, g.y);
      return [0, 0];
    }

    _micro(t) {
      const W = this._wander;
      if (t >= W.next) { W.x = (Math.random() - 0.5) * 0.08; W.y = (Math.random() - 0.5) * 0.06; W.next = t + 500 + Math.random() * 1300; }
      return [W.x, W.y];
    }

    _wanderTarget(t) {
      const W = this._wander, M = this.traits.motion;
      if (t >= W.next) {
        const far = Math.random() < 0.35;
        if (pointer.active && Math.random() < M.curiosity * 0.4) [W.x, W.y] = this._fromPoint(pointer.x, pointer.y);
        else {
          const a = Math.random() * TAU, m = far ? 0.5 + Math.random() * 0.4 : Math.random() * 0.25;
          W.x = Math.cos(a) * m; W.y = Math.sin(a) * m * 0.7;
        }
        W.next = t + (700 + Math.random() * 2800) / M.energy;
        if (far && Math.random() < 0.35) this._blink.next = t; // a big glance often comes with a blink
      }
      return [W.x, W.y];
    }

    _update(dt, t) {
      const T = this.traits, P = this.P, M = T.motion;
      this.t += dt;

      // auto-sleep
      const sa = this.opts.sleepAfter;
      if (sa > 0 && !this._asleep && this._mood !== 'sleep' && t - activity.last > sa) {
        this._asleep = true; this._asleepAt = t; this._emit('sleep');
      } else if (this._asleep && (sa <= 0 || activity.last > this._asleepAt)) this._wake();

      // which mood is showing
      let mood = this._mood;
      if (this._emote) { if (t < this._emote.until) mood = this._emote.mood; else this._emote = null; }
      if (this._asleep && !this._emote) mood = 'sleep';

      // ease the pose toward the mood
      const tgt = this._target(mood), hov = this._hover;
      const kSlow = 1 - Math.exp(-dt * 8), kFast = 1 - Math.exp(-dt * 16);
      for (const k in tgt) {
        let v = tgt[k];
        if (hov) {
          if (k === 'blush') v = Math.min(1, v + 0.25);
          else if (k === 'eyeScale') v *= 1.06;
          else if (k === 'smile' && mood === 'neutral') v += 0.2;
        }
        P[k] += (v - P[k]) * (k[0] === 'e' ? kFast : kSlow);
      }

      // gaze: a slightly under-damped spring gives eyes a natural overshoot
      const [gx, gy] = this._gazeTarget(t, mood);
      const L = this.look, tx = clamp(gx + P.biasX, -1, 1), ty = clamp(gy + P.biasY, -1, 1);
      L.vx += (150 * (tx - L.x) - 19 * L.vx) * dt; L.vy += (150 * (ty - L.y) - 19 * L.vy) * dt;
      L.x += L.vx * dt; L.y += L.vy * dt;

      // blinking
      const B = this._blink;
      if (t >= B.next) {
        if (P.blinkMul > 0.05 && mood !== 'sleep') B.start = t;
        if (!B.doubled && Math.random() < 0.18) { B.next = t + 220; B.doubled = true; }
        else { B.next = t + (M.blink * 1000 * (0.5 + Math.random())) / Math.max(0.05, P.blinkMul); B.doubled = false; }
      }
      let bl = 0;
      if (B.start >= 0) {
        const e = (t - B.start) / 1000;
        if (e < 0.07) bl = e / 0.07; else if (e < 0.1) bl = 1; else if (e < 0.24) bl = 1 - (e - 0.1) / 0.14; else B.start = -1;
      }

      // reactions
      const o = this._off;
      o.lift = o.squash = o.lean = o.lookX = o.lookY = o.jelly = 0;
      if (this._reactions.length) {
        const tmp = { lift: 0, squash: 0, lean: 0, lookX: 0, lookY: 0, jelly: 0 };
        this._reactions = this._reactions.filter((r) => {
          const p = (t - r.start) / (r.dur * 1000);
          if (p >= 1) return false;
          if (p < 0) return true;
          for (const k in tmp) tmp[k] = 0;
          REACTIONS[r.name].fn(p, tmp);
          for (const k in tmp) o[k] += tmp[k] * r.amp;
          return true;
        });
      }

      // breathing, sleepy mouth, talking
      this._bp += (dt * TAU / 3.4) * P.breathRate * M.energy;
      const br = Math.sin(this._bp);
      let mouthOpen = P.mouthOpen, mouthW = P.mouthW;
      if (P.zzz > 0.3) mouthOpen += Math.max(0, br) * 0.12 * P.zzz;
      let talkNod = 0;
      if (t < this._talkUntil) {
        const tt = this.t;
        mouthOpen = Math.max(mouthOpen, 0.12 + 0.55 * Math.abs(Math.sin(tt * 13.1) * Math.sin(tt * 5.3 + 1.3)));
        mouthW *= 0.85 + 0.2 * Math.sin(tt * 9.7);
        talkNod = 0.04 * Math.sin(tt * 9);
      }

      this._jelly *= Math.exp(-dt * 3);
      const lean = P.lean + o.lean + L.x * 3;
      const squash = P.squash + o.squash + br * 0.012 * P.breath;

      // accessory: angular spring driven by the crown's acceleration
      const g = geom(T), H = g.bottom - g.top, lr = (lean * Math.PI) / 180, A = this._accSim;
      const px = CX + L.x * 5 + Math.sin(lr) * H, py = g.top + o.lift + squash * H;
      if (A.px == null) { A.px = px; A.py = py; }
      const pvx = (px - A.px) / dt, pvy = (py - A.py) / dt;
      const ax = clamp((pvx - A.pvx) / dt, -6000, 6000), ay = clamp((pvy - A.pvy) / dt, -6000, 6000);
      A.px = px; A.py = py; A.pvx = pvx; A.pvy = pvy;
      A.v += (-140 * A.ang - 6 * A.v - ax * 0.5 + ay * 0.08 * (T.accP.tilt >= 0 ? 1 : -1)) * dt;
      A.ang = clamp(A.ang + A.v * dt, -35, 35);

      // compose the render pose and paint
      const Rp = Object.assign(this.R, P);
      Rp.lookX = L.x + o.lookX; Rp.lookY = L.y + o.lookY + talkNod;
      Rp.eyeOpen = P.eyeOpen * (1 - bl);
      Rp.squash = squash; Rp.lean = lean; Rp.lift = o.lift;
      Rp.wobble = this._reduced() ? 0 : P.wobble + this._jelly * 2.5 + o.jelly * 1.5;
      Rp.mouthOpen = mouthOpen; Rp.mouthW = mouthW;
      Rp.acc = A.ang + T.accP.tilt;
      this._apply(frame(T, Rp, this.t * M.energy));
    }

    _apply(F) {
      const refs = this.refs;
      for (const k in F) {
        const node = refs[k];
        if (!node) continue;
        const a = F[k], c = node.__av || (node.__av = {});
        for (const at in a) {
          const v = String(a[at]);
          if (c[at] !== v) { c[at] = v; node.setAttribute(at, v); }
        }
      }
    }
  }

  const create = (target, opts) => new Avatar(target, opts);

  // ───────────────────────────────────────────── <avatomo-face> custom element
  function resolveGaze(v) {
    if (!v || ['wander', 'pointer', 'viewer', 'center', 'none', 'stare'].includes(v)) return v || 'wander';
    try { const el = document.querySelector(v); return (el && el.avatar) || el || 'wander'; } catch (_) { return 'wander'; }
  }

  function defineElement(name = 'avatomo-face') {
    if (typeof customElements === 'undefined' || customElements.get(name)) return;
    if (typeof document !== 'undefined' && !document.getElementById('avatomo-style')) {
      const st = document.createElement('style');
      st.id = 'avatomo-style';
      st.textContent = `:where(${name}){display:inline-block;width:96px;height:96px}`;
      document.head.appendChild(st);
    }
    customElements.define(name, class extends HTMLElement {
      static get observedAttributes() { return ['seed', 'mood', 'gaze', 'sleep-after', 'interactive']; }
      connectedCallback() {
        if (this.avatar) return;
        this.avatar = new Avatar(this, {
          seed: this.getAttribute('seed') || '',
          mood: this.getAttribute('mood') || 'neutral',
          gaze: resolveGaze(this.getAttribute('gaze')),
          sleepAfter: Number(this.getAttribute('sleep-after')) || 0,
          interactive: this.getAttribute('interactive') !== 'false',
        });
      }
      disconnectedCallback() { if (this.avatar) { this.avatar.destroy(); this.avatar = null; } }
      attributeChangedCallback(attr, _, v) {
        const a = this.avatar;
        if (!a) return;
        if (attr === 'seed') a.setSeed(v || '');
        else if (attr === 'mood') a.setMood(v || 'neutral');
        else if (attr === 'gaze') a.setGaze(resolveGaze(v));
        else if (attr === 'sleep-after') a.opts.sleepAfter = Number(v) || 0;
        else if (attr === 'interactive') a.opts.interactive = v !== 'false';
      }
    });
  }
  defineElement();

  return {
    version: VERSION,
    create, Avatar, traits, toSVG, toDataURI, defineElement,
    moods: Object.keys(MOODS),
    reactions: Object.keys(REACTIONS),
    looks: LOOKS.slice(),
    states: STATES.slice(),
  };
});
