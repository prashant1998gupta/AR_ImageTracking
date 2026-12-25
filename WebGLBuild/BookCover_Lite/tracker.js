/* ARRISE Lite - image tracker.
 *
 * Finds a flat printed image in the camera picture and follows it. Plain JavaScript,
 * no OpenCV, no WebAssembly, no dependencies. Runs in a Web Worker (see the bottom of
 * this file) and also in Node, which is how it is tested.
 *
 *   1. Find    corners are described by 256 yes/no brightness tests and matched against
 *              the poster seen at several sizes and tilts, then a pose is voted on.
 *   2. Follow  small patches of the ORIGINAL poster are warped to how they should look
 *              right now and searched for near where they should be. Because it always
 *              compares with the original, the position never drifts.
 *   3. Predict a tiny blurred copy of the camera picture gives the phone's own movement,
 *              which carries the pose through fast motion and short losses.
 *
 * Coordinates: H is a row-major 3x3 matrix from poster pixels (of the copy passed to
 * addTarget) to camera-picture pixels.
 */
(function (root) {
'use strict';

// ------------------------------------------------------------------ small image helpers

function toGray(rgba, n) {
    var out = new Uint8Array(n);
    for (var i = 0, j = 0; i < n; i++, j += 4) out[i] = (rgba[j] * 77 + rgba[j + 1] * 150 + rgba[j + 2] * 29) >> 8;
    return out;
}

function img(d, w, h) { return { d: d, w: w, h: h }; }

function half(a) {
    var W = a.w >> 1, H = a.h >> 1, o = new Uint8Array(W * H), s = a.d, w = a.w;
    for (var y = 0, k = 0; y < H; y++) {
        var p = 2 * y * w;
        for (var x = 0; x < W; x++, p += 2, k++) o[k] = (s[p] + s[p + 1] + s[p + w] + s[p + w + 1] + 2) >> 2;
    }
    return img(o, W, H);
}

// Binomial 1-4-6-4-1 blur. Borders are copied.
function blur(a) {
    var w = a.w, h = a.h, s = a.d, t = new Uint16Array(w * h), o = new Uint8Array(s), x, y, p;
    for (y = 0; y < h; y++) for (x = 2, p = y * w + 2; x < w - 2; x++, p++)
        t[p] = s[p - 2] + s[p + 2] + 4 * (s[p - 1] + s[p + 1]) + 6 * s[p];
    for (y = 2; y < h - 2; y++) for (x = 2, p = y * w + 2; x < w - 2; x++, p++)
        o[p] = (t[p - 2 * w] + t[p + 2 * w] + 4 * (t[p - w] + t[p + w]) + 6 * t[p] + 128) >> 8;
    return img(o, w, h);
}

// Averaging resize (any ratio), so shrinking never aliases.
function resize(a, W, H) {
    var o = new Uint8Array(W * H), sx = a.w / W, sy = a.h / H, tmp = new Float32Array(W * a.h), x, y, i, v, n, f, t;
    for (x = 0; x < W; x++) {
        f = x * sx; t = Math.max(f + 1e-3, Math.min(a.w, f + Math.max(sx, 1)));
        for (y = 0; y < a.h; y++) {
            for (v = n = 0, i = Math.floor(f); i < t; i++) {
                var c = Math.min(i + 1, t) - Math.max(i, f);
                v += c * a.d[y * a.w + Math.min(i, a.w - 1)]; n += c;
            }
            tmp[y * W + x] = v / n;
        }
    }
    for (y = 0; y < H; y++) {
        f = y * sy; t = Math.max(f + 1e-3, Math.min(a.h, f + Math.max(sy, 1)));
        for (x = 0; x < W; x++) {
            for (v = n = 0, i = Math.floor(f); i < t; i++) {
                var e = Math.min(i + 1, t) - Math.max(i, f);
                v += e * tmp[Math.min(i, a.h - 1) * W + x]; n += e;
            }
            o[y * W + x] = v / n + 0.5;
        }
    }
    return img(o, W, H);
}

// ------------------------------------------------------------------ corners + descriptors

var RX = [0, 1, 2, 3, 3, 3, 2, 1, 0, -1, -2, -3, -3, -3, -2, -1];
var RY = [-3, -3, -2, -1, 0, 1, 2, 3, 3, 3, 2, 1, 0, -1, -2, -3];
var EDGE = 17, ANGLES = 32, DISC = 13;

// 256 point pairs inside a disc, turned to 32 angles. Fixed seed: poster and camera agree.
var PATTERN = (function () {
    var seed = 20261225;
    function rnd() { seed = (Math.imul(seed, 1664525) + 1013904223) | 0; return (seed >>> 0) / 4294967296; }
    function gauss() { return Math.sqrt(-2 * Math.log(rnd() + 1e-12)) * Math.cos(6.283185307 * rnd()); }
    function pt() { for (;;) { var x = gauss() * 5.6, y = gauss() * 5.6; if (x * x + y * y < 196) return [x, y]; } }
    var base = [];
    while (base.length < 256) {
        var a = pt(), b = pt(), dx = a[0] - b[0], dy = a[1] - b[1];
        if (dx * dx + dy * dy > 9) base.push([a[0], a[1], b[0], b[1]]);
    }
    var all = [];
    for (var k = 0; k < ANGLES; k++) {
        var c = Math.cos(k * 2 * Math.PI / ANGLES), s = Math.sin(k * 2 * Math.PI / ANGLES), r = new Int8Array(1024);
        for (var i = 0; i < 256; i++) {
            var q = base[i];
            r[i * 4] = Math.round(c * q[0] - s * q[1]); r[i * 4 + 1] = Math.round(s * q[0] + c * q[1]);
            r[i * 4 + 2] = Math.round(c * q[2] - s * q[3]); r[i * 4 + 3] = Math.round(s * q[2] + c * q[3]);
        }
        all.push(r);
    }
    return all;
})();

var DISC_ROWS = (function () {
    var r = []; for (var y = -DISC; y <= DISC; y++) r.push(Math.floor(Math.sqrt(DISC * DISC - y * y))); return r;
})();

// FAST-9 corners, strongest kept per grid cell so they cover the whole picture.
function corners(a, thr, want) {
    var w = a.w, h = a.h, d = a.d, off = new Int32Array(25), i, x, y, p;
    for (i = 0; i < 25; i++) off[i] = RY[i & 15] * w + RX[i & 15];
    var score = new Uint16Array(w * h), px = [], o0 = off[0], o4 = off[4], o8 = off[8], o12 = off[12];
    for (y = EDGE; y < h - EDGE; y++) {
        for (x = EDGE, p = y * w + x; x < w - EDGE; x++, p++) {
            var c = d[p], hi = c + thr, lo = c - thr, a0 = d[p + o0], a8 = d[p + o8];
            // any run of 9 covers at least one of each opposite pair
            if (!((a0 > hi || a8 > hi) && (d[p + o4] > hi || d[p + o12] > hi)) &&
                !((a0 < lo || a8 < lo) && (d[p + o4] < lo || d[p + o12] < lo))) continue;
            var up = 0, dn = 0, ok = false;
            for (i = 0; i < 25; i++) {
                var v = d[p + off[i]];
                if (v > hi) { dn = 0; if (++up === 9) { ok = true; break; } }
                else if (v < lo) { up = 0; if (++dn === 9) { ok = true; break; } }
                else up = dn = 0;
            }
            if (!ok) continue;
            var s = 0;
            for (i = 0; i < 16; i++) { var e = d[p + off[i]] - c; s += e < 0 ? -e : e; }
            score[p] = s; px.push(p);
        }
    }
    var cell = Math.max(12, Math.sqrt((w - 2 * EDGE) * (h - 2 * EDGE) / want * 2.2)) | 0;
    var gw = Math.ceil(w / cell), cells = new Map(), total = 0;
    for (i = 0; i < px.length; i++) {
        p = px[i]; var q = score[p];
        if (score[p - 1] > q || score[p + 1] >= q || score[p - w] > q || score[p + w] >= q ||
            score[p - w - 1] > q || score[p - w + 1] > q || score[p + w - 1] >= q || score[p + w + 1] >= q) continue;
        total++;
        y = (p / w) | 0; x = p - y * w;
        var k = ((y / cell) | 0) * gw + ((x / cell) | 0), l = cells.get(k);
        if (!l) cells.set(k, l = []);
        l.push({ x: x, y: y, s: q });
    }
    var out = [], lists = [];
    cells.forEach(function (l) { l.sort(function (m, n) { return n.s - m.s; }); lists.push(l); });
    for (var r = 0; out.length < want && r < 12; r++) {
        var row = [];
        for (i = 0; i < lists.length; i++) if (lists[i][r]) row.push(lists[i][r]);
        if (!row.length) break;
        if (out.length + row.length > want) row.sort(function (m, n) { return n.s - m.s; });
        for (i = 0; i < row.length && out.length < want; i++) out.push(row[i]);
    }
    out.total = total;
    return out;
}

function describe(a, sm, list) {
    var n = list.length, w = a.w, d = a.d, s = sm.d, desc = new Int32Array(n * 8), ang = new Float32Array(n);
    for (var i = 0; i < n; i++) {
        var p = list[i].y * w + list[i].x, m10 = 0, m01 = 0;
        for (var y = -DISC; y <= DISC; y++) {
            var r = DISC_ROWS[y + DISC], q = p + y * w, sum = 0;
            for (var x = -r; x <= r; x++) { var v = d[q + x]; sum += v; m10 += x * v; }
            m01 += y * sum;
        }
        var t = Math.atan2(m01, m10); ang[i] = t;
        var pat = PATTERN[((Math.round(t * ANGLES / 6.283185307) % ANGLES) + ANGLES) % ANGLES];
        for (var k = 0, b = 0; k < 8; k++) {
            var bits = 0;
            for (var j = 0; j < 32; j++, b += 4)
                if (s[p + pat[b + 1] * w + pat[b]] < s[p + pat[b + 3] * w + pat[b + 2]]) bits |= 1 << j;
            desc[i * 8 + k] = bits;
        }
    }
    return { desc: desc, ang: ang };
}

function pop(x) {
    x -= (x >>> 1) & 0x55555555; x = (x & 0x33333333) + ((x >>> 2) & 0x33333333);
    return Math.imul((x + (x >>> 4)) & 0x0f0f0f0f, 0x01010101) >>> 24;
}

// ------------------------------------------------------------------ geometry

function mul(A, B) {
    var o = new Float64Array(9);
    for (var r = 0; r < 3; r++) for (var c = 0; c < 3; c++)
        o[r * 3 + c] = A[r * 3] * B[c] + A[r * 3 + 1] * B[3 + c] + A[r * 3 + 2] * B[6 + c];
    return o;
}
function apply(H, x, y) {
    var w = H[6] * x + H[7] * y + H[8];
    return [(H[0] * x + H[1] * y + H[2]) / w, (H[3] * x + H[4] * y + H[5]) / w];
}

// Solve the symmetric n x n system M x = b in place (Gaussian elimination, partial pivot).
function solve(M, b, n) {
    for (var c = 0; c < n; c++) {
        var p = c, r, k;
        for (r = c + 1; r < n; r++) if (Math.abs(M[r * n + c]) > Math.abs(M[p * n + c])) p = r;
        if (Math.abs(M[p * n + c]) < 1e-12) return false;
        if (p !== c) { for (k = 0; k < n; k++) { var t = M[c * n + k]; M[c * n + k] = M[p * n + k]; M[p * n + k] = t; } t = b[c]; b[c] = b[p]; b[p] = t; }
        for (r = c + 1; r < n; r++) {
            var f = M[r * n + c] / M[c * n + c]; if (!f) continue;
            for (k = c; k < n; k++) M[r * n + k] -= f * M[c * n + k];
            b[r] -= f * b[c];
        }
    }
    for (c = n - 1; c >= 0; c--) { for (k = c + 1; k < n; k++) b[c] -= M[c * n + k] * b[k]; b[c] /= M[c * n + c]; }
    return true;
}

// Robust least-squares homography, starting from H. pts = [X, Y, x, y, weight, ...].
// cut0 -> cut1: residual (pixels) beyond which a point is ignored, tightened as it converges.
function refine(H, pts, W, Ht, cut0, cut1, iters, stiff) {
    var a = 2 / Math.max(W, Ht), cx = W / 2, cy = Ht / 2, n = pts.length / 5;
    // work with the poster centred and about -1..1, so all 8 numbers are of similar size
    var h = mul(H, [1 / a, 0, cx, 0, 1 / a, cy, 0, 0, 1]);
    for (var i = 0; i < 9; i++) h[i] /= h[8] || 1e-9;
    var h6 = h[6], h7 = h[7];
    for (var it = 0; it < iters; it++) {
        var cut = cut0 * Math.pow(cut1 / cut0, iters > 1 ? it / (iters - 1) : 1), c2 = cut * cut;
        var M = new Float64Array(64), b = new Float64Array(8), used = 0, sw = 0;
        for (i = 0; i < n; i++) {
            var X = (pts[i * 5] - cx) * a, Y = (pts[i * 5 + 1] - cy) * a;
            var iw = 1 / (h[6] * X + h[7] * Y + 1), u = (h[0] * X + h[1] * Y + h[2]) * iw, v = (h[3] * X + h[4] * Y + h[5]) * iw;
            var ex = pts[i * 5 + 2] - u, ey = pts[i * 5 + 3] - v, e2 = ex * ex + ey * ey;
            if (!(e2 < c2)) continue;
            var t = 1 - e2 / c2, w = pts[i * 5 + 4] * t * t; used++; sw += w;
            var Xw = X * iw, Yw = Y * iw;
            var J1 = [Xw, Yw, iw, 0, 0, 0, -u * Xw, -u * Yw], J2 = [0, 0, 0, Xw, Yw, iw, -v * Xw, -v * Yw];
            for (var r = 0; r < 8; r++) {
                var wr1 = w * J1[r], wr2 = w * J2[r];
                b[r] += wr1 * ex + wr2 * ey;
                for (var c = r; c < 8; c++) M[r * 8 + c] += wr1 * J1[c] + wr2 * J2[c];
            }
        }
        if (used < 6) return null;
        for (r = 0; r < 8; r++) { for (c = 0; c < r; c++) M[r * 8 + c] = M[c * 8 + r]; M[r * 8 + r] *= 1.0001; M[r * 8 + r] += 1e-9; }
        // perspective is the noisiest part of a small or frontal view: hold it near its last value
        if (stiff) { M[54] += stiff * sw; b[6] += stiff * sw * (h6 - h[6]); M[63] += stiff * sw; b[7] += stiff * sw * (h7 - h[7]); }
        if (!solve(M, b, 8)) return null;
        for (r = 0; r < 8; r++) h[r] += b[r];
    }
    return mul(h, [a, 0, -cx * a, 0, a, -cy * a, 0, 0, 1]);
}

function cornersOf(H, W, Ht) {
    var a = apply(H, 0, 0), b = apply(H, W, 0), c = apply(H, W, Ht), d = apply(H, 0, Ht);
    return [a[0], a[1], b[0], b[1], c[0], c[1], d[0], d[1]];
}

// A printed sheet seen by a camera: convex, not mirrored, not absurdly small or squashed.
function plausible(H, W, Ht, fw, fh) {
    var q = [[0, 0], [W, 0], [W, Ht], [0, Ht]], i;
    for (i = 0; i < 4; i++) if (!(H[6] * q[i][0] + H[7] * q[i][1] + H[8] > 0.15 * (H[6] * W / 2 + H[7] * Ht / 2 + H[8]))) return false;
    var c = cornersOf(H, W, Ht), area = 0, lo = 1e9, hi = 0;
    for (i = 0; i < 4; i++) {
        var a = i * 2, b = (a + 2) % 8, e = (a + 4) % 8;
        if ((c[b] - c[a]) * (c[e + 1] - c[b + 1]) - (c[b + 1] - c[a + 1]) * (c[e] - c[b]) <= 0) return false;
        area += c[a] * c[b + 1] - c[b] * c[a + 1];
        var len = Math.hypot(c[b] - c[a], c[b + 1] - c[a + 1]) / (i & 1 ? Ht : W);
        lo = Math.min(lo, len); hi = Math.max(hi, len);
    }
    area /= 2;
    return area > fw * fh * 0.008 && area < fw * fh * 40 && hi / lo < 6;
}

// Homography taking the unit-order corners of a w x h sheet onto 4 points.
function fromCorners(c, W, Ht) {
    var src = [0, 0, W, 0, W, Ht, 0, Ht], M = new Float64Array(64), b = new Float64Array(8);
    for (var i = 0; i < 4; i++) {
        var X = src[i * 2] / W, Y = src[i * 2 + 1] / Ht, u = c[i * 2], v = c[i * 2 + 1], r = i * 16;
        M[r] = X; M[r + 1] = Y; M[r + 2] = 1; M[r + 6] = -u * X; M[r + 7] = -u * Y; b[i * 2] = u;
        M[r + 11] = X; M[r + 12] = Y; M[r + 13] = 1; M[r + 14] = -v * X; M[r + 15] = -v * Y; b[i * 2 + 1] = v;
    }
    if (!solve(M, b, 8)) return null;
    return new Float64Array([b[0] / W, b[1] / Ht, b[2], b[3] / W, b[4] / Ht, b[5], b[6] / W, b[7] / Ht, 1]);
}

// ------------------------------------------------------------------ poster preparation

function prepareTarget(id, gray, w, h) {
    var T = { id: id, w: w, h: h, feats: null, levels: [], state: null };

    // --- for finding: the poster at several sizes, face-on and tilted either way
    var views = [], s, i, k;
    for (i = 0; i < 6; i++) { s = Math.pow(0.7071, i); views.push([s, s]); }
    for (i = 0; i < 4; i++) { s = Math.pow(0.7071, i); views.push([s * 0.58, s]); views.push([s, s * 0.58]); }
    var base = img(gray, w, h), X = [], Y = [], S = [], A = [], D = [];
    views.forEach(function (vw) {
        var W = Math.round(w * vw[0]), H = Math.round(h * vw[1]);
        if (Math.min(W, H) < 56) return;
        var v = W === w && H === h ? base : resize(base, W, H), sm = blur(v);
        var want = Math.max(40, Math.min(170, W * H / 550)) | 0;
        var c = corners(sm, 10, want);
        if (c.length < want * 0.6) c = corners(sm, 5, want);
        var f = describe(sm, blur(sm), c);
        for (var j = 0; j < c.length; j++) {
            X.push(c[j].x * w / W); Y.push(c[j].y * h / H); S.push(Math.sqrt(vw[0] * vw[1])); A.push(f.ang[j]);
            for (k = 0; k < 8; k++) D.push(f.desc[j * 8 + k]);
        }
    });
    T.feats = { n: X.length, x: new Float32Array(X), y: new Float32Array(Y), s: new Float32Array(S), a: new Float32Array(A), d: new Int32Array(D) };

    // --- for following: half-size steps, each with its best-textured spots, well spread out
    var lv = base;
    while (Math.min(lv.w, lv.h) >= 24 && T.levels.length < 5) {
        T.levels.push({ im: lv, spots: spots(lv, w / lv.w) });
        lv = half(blur(lv));
    }
    return T;
}

// Places whose texture pins them down in both directions (Shi-Tomasi), strongest and most
// spread out first.
function spots(a, k) {
    var w = a.w, h = a.h, d = a.d, R = 4, m = R + 2, list = [], x, y, i, j, step = w * h > 60000 ? 2 : 1;
    for (y = m; y < h - m; y += step) for (x = m; x < w - m; x += step) {
        var p = y * w + x, gx0 = d[p + 1] - d[p - 1], gy0 = d[p + w] - d[p - w];
        if (gx0 * gx0 + gy0 * gy0 < 64) continue;
        var xx = 0, yy = 0, xy = 0;
        for (j = -R; j <= R; j += 1) for (i = -R, p = (y + j) * w + x - R; i <= R; i++, p++) {
            var gx = d[p + 1] - d[p - 1], gy = d[p + w] - d[p - w]; xx += gx * gx; yy += gy * gy; xy += gx * gy;
        }
        var l = (xx + yy) / 2 - Math.sqrt((xx - yy) * (xx - yy) / 4 + xy * xy);
        if (l > 1500) list.push({ x: x, y: y, s: Math.sqrt(l) });
    }
    list.sort(function (p, q) { return q.s - p.s; });
    var out = [], taken = [], dist = Math.sqrt(w * h / 12);
    while (dist > 5 && out.length < 220) {
        var d2 = dist * dist;
        for (i = 0; i < list.length && out.length < 220; i++) {
            var c = list[i]; if (c.used) continue;
            for (j = 0; j < taken.length; j++) { var ex = taken[j].x - c.x, ey = taken[j].y - c.y; if (ex * ex + ey * ey < d2) break; }
            if (j === taken.length) { c.used = true; taken.push(c); out.push([(c.x + 0.5) * k - 0.5, (c.y + 0.5) * k - 0.5]); }
        }
        dist /= 1.6;
    }
    return out;
}

// ------------------------------------------------------------------ 1. find

function findTarget(T, F, tuning) {
    var ft = T.feats, n = F.n, i, j, k, m = [];
    for (i = 0; i < n; i++) {
        var q = i * 8, d0 = F.d[q], d1 = F.d[q + 1], b1 = 78, b2 = 78, bi = -1;
        for (j = 0, k = 0; j < ft.n; j++, k += 8) {
            var e = pop(d0 ^ ft.d[k]) + pop(d1 ^ ft.d[k + 1]);
            if (e > 21) continue;                                   // most pairs stop here
            e += pop(F.d[q + 2] ^ ft.d[k + 2]) + pop(F.d[q + 3] ^ ft.d[k + 3]);
            if (e > 44) continue;
            e += pop(F.d[q + 4] ^ ft.d[k + 4]) + pop(F.d[q + 5] ^ ft.d[k + 5]) + pop(F.d[q + 6] ^ ft.d[k + 6]) + pop(F.d[q + 7] ^ ft.d[k + 7]);
            if (e < b1) {
                // the same spot seen at another size is not a rival
                if (bi >= 0 && Math.abs(ft.x[bi] - ft.x[j]) + Math.abs(ft.y[bi] - ft.y[j]) > 24) b2 = b1;
                b1 = e; bi = j;
            } else if (e < b2 && Math.abs(ft.x[bi] - ft.x[j]) + Math.abs(ft.y[bi] - ft.y[j]) > 24) b2 = e;
        }
        if (bi >= 0 && b1 < 0.86 * b2) m.push({ X: ft.x[bi], Y: ft.y[bi], x: F.x[i], y: F.y[i], r: F.a[i] - ft.a[bi], s: Math.log2(ft.s[bi] * F.s[i]), q: b1 / b2 });
    }
    if (m.length < 8) return null;

    // matches that belong to a real poster agree on how much it is turned and how big it is
    var RB = 18, SB = 9, hist = new Float32Array(RB * SB);
    m.forEach(function (o) {
        o.rb = Math.floor(((o.r / 6.283185307) % 1 + 1) % 1 * RB) % RB;
        o.sb = Math.max(0, Math.min(SB - 1, Math.round(o.s * 1.4 + 6)));
        hist[o.sb * RB + o.rb]++;
    });
    var peaks = [];
    for (i = 0; i < SB; i++) for (j = 0; j < RB; j++) {
        var v = 0;
        for (var a = -1; a <= 1; a++) for (var b = -1; b <= 1; b++) if (i + a >= 0 && i + a < SB) v += hist[(i + a) * RB + (j + b + RB) % RB];
        peaks.push([v, i, j]);
    }
    peaks.sort(function (p, r) { return r[0] - p[0]; });

    for (k = 0; k < 2; k++) {
        var pk = peaks[k]; if (pk[0] < 7) break;
        var c = m.filter(function (o) { var dr = Math.abs(o.rb - pk[2]); return Math.min(dr, RB - dr) <= 1 && Math.abs(o.sb - pk[1]) <= 1; });
        c.sort(function (p, r) { return p.q - r.q; });
        var H = vote(c, T, F);
        if (H) return H;
    }
    return null;
}

var rs = 12345;
function rand(n) { rs = (Math.imul(rs, 1103515245) + 12345) & 0x7fffffff; return (rs >> 8) % n; }

function vote(c, T, F) {
    var n = c.length, best = 0, bestA = null, thr = 7 * 7, it, i;
    for (it = 0; it < 260; it++) {
        var pool = Math.min(n, 6 + (it * n / 160 | 0)), a = c[rand(pool)], b = c[rand(pool)], d = c[rand(pool)];
        var x1 = b.X - a.X, y1 = b.Y - a.Y, x2 = d.X - a.X, y2 = d.Y - a.Y, det = x1 * y2 - x2 * y1;
        if (Math.abs(det) < T.w * T.h * 0.004) continue;
        var u1 = b.x - a.x, v1 = b.y - a.y, u2 = d.x - a.x, v2 = d.y - a.y;
        var A = (u1 * y2 - u2 * y1) / det, B = (u2 * x1 - u1 * x2) / det, C = (v1 * y2 - v2 * y1) / det, D = (v2 * x1 - v1 * x2) / det;
        if (A * D - B * C < 0.004) continue;                        // mirrored or vanishing
        var tx = a.x - A * a.X - B * a.Y, ty = a.y - C * a.X - D * a.Y, inl = 0;
        for (i = 0; i < n; i++) {
            var ex = A * c[i].X + B * c[i].Y + tx - c[i].x, ey = C * c[i].X + D * c[i].Y + ty - c[i].y;
            if (ex * ex + ey * ey < thr) inl++;
        }
        if (inl > best) { best = inl; bestA = [A, B, tx, C, D, ty, 0, 0, 1]; if (inl > n * 0.8) break; }
    }
    if (best < 7) return null;
    var pts = [];
    for (i = 0; i < n; i++) pts.push(c[i].X, c[i].Y, c[i].x, c[i].y, 1);
    var H = refine(bestA, pts, T.w, T.h, 14, 5, 7, 0.5) || new Float64Array(bestA);
    return plausible(H, T.w, T.h, F.w, F.h) ? H : (plausible(bestA, T.w, T.h, F.w, F.h) ? new Float64Array(bestA) : null);
}

// ------------------------------------------------------------------ 2. follow

var PR = 4, PN = 81, tpl = new Float32Array(PN);

// Look for up to `count` poster patches in one picture (im = camera picture shrunk by k).
function searchPatches(T, im, k, H, count, R) {
    var h = [H[0] / k, H[1] / k, H[2] / k + (0.5 / k - 0.5), H[3] / k, H[4] / k, H[5] / k + (0.5 / k - 0.5), H[6], H[7], H[8]];
    // (pixel centres: big (x+.5)/k - .5) - the constant must ride on the homogeneous part
    var o = 0.5 / k - 0.5;
    h[0] = H[0] / k + o * H[6]; h[1] = H[1] / k + o * H[7]; h[2] = H[2] / k + o * H[8];
    h[3] = H[3] / k + o * H[6]; h[4] = H[4] / k + o * H[7]; h[5] = H[5] / k + o * H[8];

    var cx = T.w / 2, cy = T.h / 2, s = localScale(h, cx, cy);
    var L = Math.max(0, Math.min(T.levels.length - 1, Math.round(Math.log2(1 / s))));
    var list = T.levels[L].spots, w = im.w, hh = im.h, d = im.d, pts = [], tried = 0, sum = 0, m = PR + R + 1;
    var span = 2 * R + 1, resp = new Float32Array(span * span);

    for (var q = 0; q < list.length && tried < count; q++) {
        var X = list[q][0], Y = list[q][1], ww = h[6] * X + h[7] * Y + h[8];
        if (ww <= 0) continue;
        var u = (h[0] * X + h[1] * Y + h[2]) / ww, v = (h[3] * X + h[4] * Y + h[5]) / ww, ix = Math.round(u), iy = Math.round(v);
        if (ix < m || iy < m || ix >= w - m || iy >= hh - m) continue;

        // local 2x2 of the warp, inverted: one camera pixel -> how far on the poster
        var a = (h[0] - u * h[6]) / ww, b = (h[1] - u * h[7]) / ww, c = (h[3] - v * h[6]) / ww, e = (h[4] - v * h[7]) / ww, det = a * e - b * c;
        if (det < 1e-5) continue;
        var l = Math.max(0, Math.min(T.levels.length - 1, Math.round(-0.5 * Math.log2(det)))), lev = T.levels[l].im, z = 1 / (1 << l);
        var ia = e / det * z, ib = -b / det * z, ic = -c / det * z, ie = a / det * z;
        // sample the poster exactly where whole camera pixels fall
        var bx = (X + 0.5) * z - 0.5 + ia * (ix - u) + ib * (iy - v), by = (Y + 0.5) * z - 0.5 + ic * (ix - u) + ie * (iy - v);
        var mean = 0, n = 0, i, j, out = false, lw = lev.w, lh = lev.h, ld = lev.d;
        for (j = -PR; j <= PR && !out; j++) for (i = -PR; i <= PR; i++) {
            var sx = bx + ia * i + ib * j, sy = by + ic * i + ie * j;
            if (sx < 0 || sy < 0 || sx >= lw - 1 || sy >= lh - 1) { out = true; break; }
            var fx = sx | 0, fy = sy | 0, p = fy * lw + fx; sx -= fx; sy -= fy;
            var val = (ld[p] * (1 - sx) + ld[p + 1] * sx) * (1 - sy) + (ld[p + lw] * (1 - sx) + ld[p + lw + 1] * sx) * sy;
            tpl[n++] = val; mean += val;
        }
        if (out) continue;
        mean /= PN; var nn = 0;
        for (i = 0; i < PN; i++) { tpl[i] -= mean; nn += tpl[i] * tpl[i]; }
        if (nn < PN * 12) continue;                                 // washed out at this size
        nn = 1 / Math.sqrt(nn); for (i = 0; i < PN; i++) tpl[i] *= nn;
        tried++;

        var best = -1, bx0 = 0, by0 = 0;
        for (var dy = -R; dy <= R; dy++) for (var dx = -R; dx <= R; dx++) {
            var S = 0, SS = 0, C = 0; n = 0;
            for (j = -PR; j <= PR; j++) {
                p = (iy + dy + j) * w + ix + dx - PR;
                for (i = 0; i < 9; i++, p++, n++) { val = d[p]; S += val; SS += val * val; C += val * tpl[n]; }
            }
            var vv = SS - S * S / PN, r = vv > PN * 4 ? C / Math.sqrt(vv) : -1;
            resp[(dy + R) * span + dx + R] = r;
            if (r > best) { best = r; bx0 = dx; by0 = dy; }
        }
        if (best < 0.62) continue;
        if (Math.abs(bx0) === R || Math.abs(by0) === R) { if (best < 0.8) continue; }
        var ox = 0, oy = 0, t = (by0 + R) * span + bx0 + R;
        if (Math.abs(bx0) < R) { var rl = resp[t - 1], rr = resp[t + 1]; if (rl > -1 && rr > -1) ox = 0.5 * (rl - rr) / Math.min(-1e-6, rl + rr - 2 * best); }
        if (Math.abs(by0) < R) { rl = resp[t - span]; rr = resp[t + span]; if (rl > -1 && rr > -1) oy = 0.5 * (rl - rr) / Math.min(-1e-6, rl + rr - 2 * best); }
        ox = Math.max(-0.5, Math.min(0.5, ox)); oy = Math.max(-0.5, Math.min(0.5, oy));
        var mx = ix + bx0 + ox, my = iy + by0 + oy;
        pts.push(X, Y, (mx + 0.5) * k - 0.5, (my + 0.5) * k - 0.5, (best - 0.5) * (best - 0.5) * 4);
        sum += best;
    }
    return { pts: pts, tried: tried, score: pts.length ? sum / (pts.length / 5) : 0 };
}

function localScale(h, x, y) {
    var w = h[6] * x + h[7] * y + h[8], u = (h[0] * x + h[1] * y + h[2]) / w, v = (h[3] * x + h[4] * y + h[5]) / w;
    return Math.sqrt(Math.abs(((h[0] - u * h[6]) * (h[4] - v * h[7]) - (h[1] - u * h[7]) * (h[3] - v * h[6])) / (w * w)));
}

function inliers(H, pts, cut) {
    var n = 0; cut *= cut;
    for (var i = 0; i < pts.length; i += 5) {
        var p = apply(H, pts[i], pts[i + 1]), ex = p[0] - pts[i + 2], ey = p[1] - pts[i + 3];
        if (ex * ex + ey * ey < cut) n++;
    }
    return n;
}

function follow(T, P, H, first) {
    var W = T.w, Hh = T.h, s;
    // coarse: quarter picture when the jump may be big, then half
    if (first) {
        s = searchPatches(T, P[1], 2, H, 40, 6);
        if (s.pts.length < 40) return null;
        H = refine(H, s.pts, W, Hh, 16, 5, 7, 0.2); if (!H) return null;
    } else {
        s = searchPatches(T, P[1], 2, H, 26, 5);
        if (s.pts.length < 30) return null;
        var H1 = refine(H, s.pts, W, Hh, 12, 4, 6, 1); if (!H1) return null;
        H = H1;
    }
    // fine: full picture, a few pixels around the answer so far
    s = searchPatches(T, P[0], 1, H, 80, 3);
    if (s.pts.length < 30) return null;
    H = refine(H, s.pts, W, Hh, 5, 2, 7, 0.02); if (!H) return null;
    var inl = inliers(H, s.pts, 2), need = Math.max(first ? 12 : 9, s.tried * (first ? 0.4 : 0.25));
    if (inl < need || !plausible(H, W, Hh, P[0].w, P[0].h)) return null;
    return { H: H, inliers: inl, tried: s.tried, score: s.score };
}

// ------------------------------------------------------------------ 3. the phone's own movement

// Tiny blurred picture, brightness-normalised.
function tiny(a) {
    var W = 64, H = Math.max(24, Math.round(64 * a.h / a.w)); if (a.h > a.w) { H = 64; W = Math.max(24, Math.round(64 * a.w / a.h)); }
    var r = blur(resize(a, W, H)), o = new Float32Array(W * H), m = 0, s = 0, i;
    for (i = 0; i < o.length; i++) m += r.d[i]; m /= o.length;
    for (i = 0; i < o.length; i++) { o[i] = r.d[i] - m; s += o[i] * o[i]; }
    s = 1 / Math.sqrt(s / o.length + 4); for (i = 0; i < o.length; i++) o[i] *= s;
    return { d: o, w: W, h: H, k: a.w / W };
}

// Shift + turn + zoom that takes picture A onto picture B. Returns a 3x3 in camera pixels.
function motion(A, B) {
    var w = A.w, h = A.h, a = A.d, b = B.d, R = 7, best = 1e9, zero = 0, bx = 0, by = 0, x, y, i;
    if (B.w !== w || B.h !== h) return null;
    for (var dy = -R; dy <= R; dy++) for (var dx = -R; dx <= R; dx++) {
        var s = 0, n = 0;
        for (y = Math.max(1, -dy + 1); y < h - 1 - Math.max(0, dy); y += 2) for (x = Math.max(1, -dx + 1), i = y * w + x; x < w - 1 - Math.max(0, dx); x += 2, i += 2) {
            var e = a[i] - b[i + dy * w + dx]; s += e * e; n++;
        }
        s /= n; s *= 1 + 0.004 * (dx * dx + dy * dy);
        if (!dx && !dy) zero = s;
        if (s < best) { best = s; bx = dx; by = dy; }
    }
    if (best > zero * 0.98) { bx = by = 0; }
    // p' = c + [1+z -r; r 1+z] (p - c) + t
    var tx = bx, ty = by, z = 0, r = 0, cx = w / 2, cy = h / 2, ok = false;
    for (var it = 0; it < 7; it++) {
        var M = new Float64Array(16), g = new Float64Array(4), cnt = 0, err = 0;
        for (y = 2; y < h - 2; y++) for (x = 2; x < w - 2; x++) {
            var px = x - cx, py = y - cy, ux = cx + (1 + z) * px - r * py + tx, uy = cy + r * px + (1 + z) * py + ty;
            if (ux < 1 || uy < 1 || ux >= w - 2 || uy >= h - 2) continue;
            var fx = ux | 0, fy = uy | 0, p = fy * w + fx, qx = ux - fx, qy = uy - fy;
            var v = (b[p] * (1 - qx) + b[p + 1] * qx) * (1 - qy) + (b[p + w] * (1 - qx) + b[p + w + 1] * qx) * qy;
            i = y * w + x; e = a[i] - v; var ae = Math.abs(e); if (ae > 1.2) continue;
            var gx = (a[i + 1] - a[i - 1]) * 0.5, gy = (a[i + w] - a[i - w]) * 0.5;
            var J = [gx, gy, gx * px + gy * py, -gx * py + gy * px], wt = 1 / (1 + ae * 3);
            for (var q = 0; q < 4; q++) { g[q] += wt * J[q] * e; for (var c = 0; c < 4; c++) M[q * 4 + c] += wt * J[q] * J[c]; }
            cnt++; err += ae;
        }
        if (cnt < w * h * 0.25) break;
        for (q = 0; q < 4; q++) M[q * 5] = M[q * 5] * 1.001 + 0.05;
        M[10] += 20; M[15] += 20;
        if (!solve(M, g, 4)) break;
        tx += g[0]; ty += g[1]; z += g[2]; r += g[3]; ok = true;
        if (Math.abs(g[0]) + Math.abs(g[1]) < 0.01) break;
    }
    if (!ok || Math.abs(z) > 0.25 || Math.abs(r) > 0.35 || Math.abs(tx) > 12 || Math.abs(ty) > 12) { tx = bx; ty = by; z = r = 0; }
    var k = A.k, Cx = cx * k, Cy = cy * k;
    var S = new Float64Array([1 + z, -r, Cx + tx * k - (1 + z) * Cx + r * Cy, r, 1 + z, Cy + ty * k - r * Cx - (1 + z) * Cy, 0, 0, 1]);
    S.flow = [tx * k, ty * k, r, z];
    return S;
}

// ------------------------------------------------------------------ steadying

// One-Euro filter on the poster's four corners: very steady when the phone is still,
// practically no lag when it moves.
function Steady() { this.v = null; }
Steady.prototype.reset = function () { this.v = null; };
Steady.prototype.run = function (c, dt, unit) {
    if (!this.v) { this.v = c.slice(); this.d = [0, 0, 0, 0, 0, 0, 0, 0]; return c; }
    dt = Math.max(0.008, Math.min(0.1, dt));
    var sp = 0, i, ad = 1 / (1 + 1 / (2 * Math.PI * 4 * dt));
    for (i = 0; i < 8; i++) { this.d[i] += ad * ((c[i] - this.v[i]) / dt - this.d[i]); sp += this.d[i] * this.d[i]; }
    sp = Math.sqrt(sp / 4) / unit;                                  // corner speed, picture-widths per second
    var fc = 1.4 + 700 * Math.max(0, sp - 0.012), al = 1 / (1 + 1 / (2 * Math.PI * fc * dt));
    for (i = 0; i < 8; i++) this.v[i] += al * (c[i] - this.v[i]);
    return this.v.slice();
};

// ------------------------------------------------------------------ the tracker

function Tracker() {
    this.targets = []; this.active = null; this.H = null; this.lost = 0; this.next = 0; this.frame = 0;
    this.prev = null; this.thr = 14; this.steady = new Steady(); this.time = 0; this.age = 0;
}

Tracker.prototype.addTarget = function (id, rgbaOrGray, w, h) {
    var g = rgbaOrGray.length === w * h ? new Uint8Array(rgbaOrGray) : toGray(rgbaOrGray, w * h);
    var T = prepareTarget(id, g, w, h);
    this.targets.push(T);
    return { features: T.feats.n, spots: T.levels.length ? T.levels[Math.min(1, T.levels.length - 1)].spots.length : 0 };
};

Tracker.prototype.reset = function () { this.active = null; this.H = null; this.prev = null; this.lost = 0; this.steady.reset(); };

Tracker.prototype._features = function (P, wide) {
    var lists = [], self = this, n = 0;
    // the full picture finds normal and distant posters, the half picture very close ones
    [[P[0], 1, wide ? 420 : 340], [P[1], 2, 150]].forEach(function (l, i) {
        if (Math.min(l[0].w, l[0].h) < 80) return;
        var sm = blur(l[0]), c = corners(sm, i ? Math.max(5, self.thr - 3) : self.thr, l[2]);
        if (!i) { if (c.total > 1400) self.thr = Math.min(40, self.thr + 2); else if (c.total < 450) self.thr = Math.max(5, self.thr - 2); }
        lists.push([c, describe(sm, blur(sm), c), l[1]]); n += c.length;
    });
    var F = { n: n, w: P[0].w, h: P[0].h, x: new Float32Array(n), y: new Float32Array(n), s: new Float32Array(n), a: new Float32Array(n), d: new Int32Array(n * 8) }, o = 0;
    lists.forEach(function (l) {
        for (var i = 0; i < l[0].length; i++, o++) {
            F.x[o] = (l[0][i].x + 0.5) * l[2] - 0.5; F.y[o] = (l[0][i].y + 0.5) * l[2] - 0.5; F.s[o] = l[2]; F.a[o] = l[1].ang[i];
        }
        F.d.set(l[1].desc, (o - l[0].length) * 8);
    });
    return F;
};

// One camera picture in, the current answer out.
//   status 'tracked'  H is measured in this picture
//          'coasting' poster briefly not visible, H carried along by the phone's movement
//          'none'     nothing in view
Tracker.prototype.process = function (gray, w, h, timeMs, every) {
    var full = img(gray, w, h), P = [full, half(full)], small = tiny(P[1]), S = null, res = null, T = this.active;
    small.k = w / small.w;
    var dt = this.time ? (timeMs - this.time) / 1000 : 0.033; this.time = timeMs; this.frame++;
    if (this.prev) S = motion(this.prev, small);
    this.prev = small;

    if (T) {
        var guess = S ? mul(S, this.H) : this.H;
        res = follow(T, P, guess, false) || (S ? follow(T, P, this.H, false) : null);
        if (!res) { this.H = guess; this.lost += dt; }
    }
    // `every`: while the video floats, look for the poster only now and then so motion stays smooth
    if (!res && (T || this.frame % (every || 1) === 0)) {
        // While coasting look only for the same poster; otherwise take the posters in turn.
        var list = T ? [T] : this.targets.length ? [this.targets[this.next++ % this.targets.length]] : [];
        if (!T && this.targets.length > 1) list.push(this.targets[this.next++ % this.targets.length]);
        if (list.length) {
            var F = this._features(P, true);
            for (var i = 0; i < list.length && !res; i++) {
                var H = findTarget(list[i], F);
                if (H && (res = follow(list[i], P, H, true))) {
                    // confirm from the refined pose: a false find never survives twice
                    var again = follow(list[i], P, res.H, true);
                    res = again;
                    if (res) { if (this.active !== list[i] || this.lost > 0.25) { this.steady.reset(); this.age = 0; } this.active = T = list[i]; }
                }
            }
        }
    }

    var out = { status: 'none', id: null, H: null, flow: S ? [S.flow[0] / h, S.flow[1] / h, S.flow[2], S.flow[3]] : [0, 0, 0, 0] };
    if (res) {
        this.lost = 0; this.age++;
        this.H = res.H;
        var c = this.steady.run(cornersOf(res.H, T.w, T.h), dt, Math.max(w, h));
        out.status = 'tracked'; out.id = T.id; out.H = fromCorners(c, T.w, T.h) || res.H; out.raw = res.H;
        out.inliers = res.inliers; out.tried = res.tried; out.score = res.score;
    } else if (T) {
        if (this.lost > 0.35 || !plausible(this.H, T.w, T.h, w, h)) { this.active = null; this.H = null; this.lost = 0; this.steady.reset(); }
        else { out.status = 'coasting'; out.id = T.id; out.H = this.H; this.steady.reset(); }
    }
    return out;
};

var api = { Tracker: Tracker, toGray: toGray, fromCorners: fromCorners, cornersOf: cornersOf, apply: apply, mul: mul, resize: resize, img: img };
if (typeof module !== 'undefined' && module.exports) module.exports = api;
else root.ARTrack = api;

// ------------------------------------------------------------------ worker front end

if (typeof WorkerGlobalScope !== 'undefined' && root instanceof WorkerGlobalScope) {
    var tracker = new Tracker(), pad = null;
    // Pixels of a camera picture that was handed over as an image.
    var pixels = function (b, w, h) {
        if (!pad || pad.canvas.width !== w || pad.canvas.height !== h) pad = new OffscreenCanvas(w, h).getContext('2d', { willReadFrequently: true });
        pad.drawImage(b, 0, 0, w, h); b.close();
        return pad.getImageData(0, 0, w, h).data;
    };
    // 1 = the same picture. null = too plain to tell.
    var likeness = function (p, q) {
        var a = 0, b = 0, aa = 0, bb = 0, ab = 0, n = 0;
        for (var i = 1; i < p.length; i += 52) { a += p[i]; b += q[i]; aa += p[i] * p[i]; bb += q[i] * q[i]; ab += p[i] * q[i]; n++; }
        aa -= a * a / n; bb -= b * b / n;
        return bb < n * 60 ? null : (ab - a * b / n) / Math.sqrt(aa * bb + 1e-9);
    };
    root.onmessage = function (e) {
        var m = e.data;
        try {
            if (m.type === 'target') {
                var info = tracker.addTarget(m.id, new Uint8ClampedArray(m.rgba), m.w, m.h);
                root.postMessage({ type: 'ready', id: m.id, info: info });
            } else if (m.type === 'reset') {
                tracker.reset();
            } else if (m.type === 'frame') {
                var px = m.rgba && new Uint8ClampedArray(m.rgba), same = null, grab = null, t0 = performance.now();
                if (m.bitmap) {
                    if (!px) { px = pixels(m.bitmap, m.w, m.h); grab = performance.now() - t0; }
                    else { try { same = likeness(pixels(m.bitmap, m.w, m.h), px); } catch (e) { same = 0; } }
                    t0 = performance.now();
                }
                var r = tracker.process(toGray(px, m.w * m.h), m.w, m.h, m.time, m.every);
                r.type = 'pose'; r.seq = m.seq; r.w = m.w; r.h = m.h; r.ms = performance.now() - t0; r.same = same; r.grab = grab;
                root.postMessage(r);
            }
        } catch (err) {
            root.postMessage({ type: 'error', seq: m.seq, message: String(err && err.stack || err) });
        }
    };
}
})(typeof self !== 'undefined' ? self : this);
