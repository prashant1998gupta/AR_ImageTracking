/* ARRISE Lite - the page around the tracker: camera, picture-locked drawing, video, sound, UI.
 * No Unity, no libraries. Settings come from window.AR_CONFIG, written by the Super Editor.
 *
 * Why it looks glued on: the camera picture that was measured and the video drawn on it are
 * shown together, in the same refresh. The overlay is never a frame ahead or behind.
 */
(function () {
'use strict';
var CFG = window.AR_CONFIG, $ = function (id) { return document.getElementById(id); };
var opt = Object.assign({
    play: 'poster',             // 'poster' = on the print, 'centre' = always in the middle of the screen
    keepPlaying: true,          // poster out of view: the video lifts off and carries on in the centre
    loop: true, resume: true,
    glide: 0.7, fill: 0.92, softEdge: 0.12, dim: 0.6, glow: 0.75, glowSize: 2.4,
    follow: 1, depth: 1, recentre: 0.6, smooth: 0.16,
    close: true, sound: true
}, CFG.options || {});

var DEBUG = /[?&]ardebug=1\b/.test(location.search);
var LONG = 640;                 // size of the picture given to the tracker (long side)
var SMALL = 480;                // the same on phones that cannot keep up
var slowSearch = 0, slowTrack = 0, grabMs = 0;
var canvas = $('gl'), cam = $('cam'), grab = document.createElement('canvas');
var g2 = grab.getContext('2d', { willReadFrequently: true });
var items = CFG.targets, byId = {}, worker, ready = 0, busy = false, seq = 0, sentAt = 0;
var pw = 0, ph = 0, cw = 1, ch = 1, started = false, muted = !opt.sound;
var stats = window.__ar = { state: 'boot', poses: 0, track: 0, ms: 0, fps: 0, status: 'none', id: null, found: 0, lost: 0, errors: [] };

var safe = window.ARSafety || { note: function () {}, camera: function () {}, state: function () {}, drop: function () {}, restart: function () { location.reload(); }, text: function () { return ''; } };

function log(name, data) { try { var a = window.arAnalytics; if (a) (a[name] ? a[name].apply(a, data || []) : a.track(name, data && data[0])); } catch (e) {} }

// ------------------------------------------------------------------ drawing

function graphics() { return canvas.getContext('webgl', { alpha: false, antialias: false, depth: false, stencil: false, powerPreference: 'high-performance', preserveDrawingBuffer: /[?&]keep=1\b/.test(location.search) }); }
var gl = graphics();
var progs = {}, quad, camTex = [null, null], shown = 0, glowTex, glowFbo;

var VS = 'attribute vec2 p;varying vec2 v;uniform mat3 m;void main(){v=p;vec3 q=m*vec3(p,1.);gl_Position=vec4(q.xy,0.,q.z);}';
// Phones really do calculate "mediump" coarsely, which makes a large picture swim by half a pixel. Computers do not.
var PREC = '#ifdef GL_FRAGMENT_PRECISION_HIGH\nprecision highp float;\n#else\nprecision mediump float;\n#endif\n';
var HEAD = PREC + 'varying vec2 v;uniform sampler2D t;uniform vec4 c,a;uniform vec2 e,x,n;uniform float o;uniform vec3 k;' +
    // edge fade: e = width of the fade on each axis, as a fraction of the video
    'float edge(){vec2 d=min(v,1.-v);vec2 s=clamp(d/max(e,vec2(1e-4)),0.,1.);s=s*s*(3.-2.*s);return s.x*s.y;}' +
    'vec2 at(vec4 r,vec2 d){return r.xy+clamp(v+d,x/r.zw,1.-x/r.zw)*r.zw;}vec2 uv(vec4 r){return at(r,vec2(0.));}' +
    // n = how far apart to look when the video is drawn smaller than it is; keeps fine lines from flickering
    'vec3 tap(vec4 r){if(n.x<=0.)return texture2D(t,uv(r)).rgb;return (texture2D(t,at(r,n*vec2(.375,.125))).rgb+texture2D(t,at(r,n*vec2(-.125,.375))).rgb+texture2D(t,at(r,n*vec2(-.375,-.125))).rgb+texture2D(t,at(r,n*vec2(.125,-.375))).rgb)*.25;}';
var FS = {
    camera: PREC + 'varying vec2 v;uniform sampler2D t;void main(){gl_FragColor=vec4(texture2D(t,v).rgb,1.);}',
    flat: 'precision mediump float;uniform vec4 c;void main(){gl_FragColor=c;}',
    normal: HEAD + 'void main(){float f=o*edge();gl_FragColor=vec4(tap(c)*f,f);}',
    // Colour in one half (already multiplied by the mask, on black), mask in the other.
    packed: HEAD + 'void main(){float m=clamp((tap(a).g-.03)*1.075,0.,1.),f=o*edge();' +
        'vec3 q=min(tap(c),vec3(m));gl_FragColor=vec4(q*f,m*f);}',
    // Live green/blue-screen removal, for videos that were not converted.
    chroma: HEAD + 'void main(){vec3 q=texture2D(t,uv(c)).rgb;float n=dot(q,k)-max(dot(q,vec3(1.)-k)*.5,max(q.r*(1.-k.r),max(q.g*(1.-k.g),q.b*(1.-k.b))));' +
        'float m=1.-smoothstep(.06,.30,n);vec3 d=q-k*max(n,0.);float f=o*edge();gl_FragColor=vec4(min(d,vec3(1.))*m*f,m*f);}',
    shadow: HEAD + 'float s(vec2 d){vec2 w=clamp(v+d,x/a.zw,1.-x/a.zw);return texture2D(t,a.xy+w*a.zw).g;}void main(){float r=.018;' +
        'float m=(s(vec2(0.))+s(vec2(r,0.))+s(vec2(-r,0.))+s(vec2(0.,r))+s(vec2(0.,-r))+s(vec2(r,r)*.7)+s(vec2(-r,r)*.7)+s(vec2(r,-r)*.7)+s(vec2(-r,-r)*.7))/9.;gl_FragColor=vec4(0.,0.,0.,m*o*edge());}',
    shrink: HEAD + 'void main(){vec3 s=vec3(0.);for(int i=0;i<4;i++)for(int j=0;j<4;j++){vec2 q=clamp(v+(vec2(float(i),float(j))-1.5)*.03,.01,.99);s+=texture2D(t,c.xy+q*c.zw).rgb;}gl_FragColor=vec4(s/16.,1.);}',
    glow: 'precision mediump float;varying vec2 v;uniform sampler2D t;uniform float o;void main(){vec2 d=abs(v*2.-1.);d=1.-d;vec2 s=d*d*(3.-2.*d);float f=s.x*s.y*o;gl_FragColor=vec4(texture2D(t,.15+v*.7).rgb*f,f*.35);}'
};

function program(name) {
    if (progs[name]) return progs[name];
    var p = gl.createProgram();
    [[gl.VERTEX_SHADER, VS], [gl.FRAGMENT_SHADER, FS[name]]].forEach(function (s) {
        var o = gl.createShader(s[0]); gl.shaderSource(o, s[1]); gl.compileShader(o);
        if (!gl.getShaderParameter(o, gl.COMPILE_STATUS) && !gl.isContextLost()) throw new Error(name + ': ' + gl.getShaderInfoLog(o));
        gl.attachShader(p, o);
    });
    gl.bindAttribLocation(p, 0, 'p'); gl.linkProgram(p);
    var u = {}; 'm t c a e x n o k'.split(' ').forEach(function (n) { u[n] = gl.getUniformLocation(p, n); });
    return (progs[name] = { p: p, u: u });
}
function texture() {
    var t = gl.createTexture(); gl.bindTexture(gl.TEXTURE_2D, t);
    [[gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE], [gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE], [gl.TEXTURE_MIN_FILTER, gl.LINEAR], [gl.TEXTURE_MAG_FILTER, gl.LINEAR]].forEach(function (a) { gl.texParameteri(gl.TEXTURE_2D, a[0], a[1]); });
    gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGB, 1, 1, 0, gl.RGB, gl.UNSIGNED_BYTE, new Uint8Array(3));
    return t;
}
function setupGL() {
    progs = {}; quad = gl.createBuffer(); gl.bindBuffer(gl.ARRAY_BUFFER, quad);
    gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([0, 0, 1, 0, 0, 1, 1, 1]), gl.STATIC_DRAW);
    gl.enableVertexAttribArray(0); gl.vertexAttribPointer(0, 2, gl.FLOAT, false, 0, 0);
    camTex = [texture(), texture()];
    glowTex = texture(); gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, 8, 8, 0, gl.RGBA, gl.UNSIGNED_BYTE, null);
    glowFbo = gl.createFramebuffer(); gl.bindFramebuffer(gl.FRAMEBUFFER, glowFbo);
    gl.framebufferTexture2D(gl.FRAMEBUFFER, gl.COLOR_ATTACHMENT0, gl.TEXTURE_2D, glowTex, 0); gl.bindFramebuffer(gl.FRAMEBUFFER, null);
    gl.disable(gl.DEPTH_TEST); gl.disable(gl.CULL_FACE); gl.blendFunc(gl.ONE, gl.ONE_MINUS_SRC_ALPHA);
    items.forEach(function (it) { it.tex = texture(); it.last = texture(); it.frame = -1; it.wrap = 0; it.hasPicture = false; });
    dirty = true;
}
function upload(tex, el) {
    gl.bindTexture(gl.TEXTURE_2D, tex);
    try { gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGB, gl.RGB, gl.UNSIGNED_BYTE, el); return true; } catch (e) { note('upload ' + e.message); return false; }
}
// m: row-major 3x3 from the unit square (y down) to clip space
function draw(name, m, tex, it, set) {
    var P = program(name), u = P.u; gl.useProgram(P.p);
    gl.uniformMatrix3fv(u.m, false, [m[0], m[3], m[6], m[1], m[4], m[7], m[2], m[5], m[8]]);
    if (tex) gl.bindTexture(gl.TEXTURE_2D, tex);
    if (it) {
        gl.uniform4fv(u.c, it.col); if (u.a) gl.uniform4fv(u.a, it.alp);
        if (u.x) gl.uniform2f(u.x, 0.75 / (it.video.videoWidth || 512), 0.75 / (it.video.videoHeight || 512));
        if (u.k) gl.uniform3fv(u.k, it.key);
    }
    set = set || {};
    if (u.e) gl.uniform2fv(u.e, set.e || [0, 0]);
    if (u.n) gl.uniform2fv(u.n, set.n || [0, 0]);
    if (u.o) gl.uniform1f(u.o, set.o == null ? 1 : set.o);
    if (set.c) gl.uniform4fv(u.c, set.c);
    gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
}

function mul(A, B) { var o = []; for (var r = 0; r < 3; r++) for (var c = 0; c < 3; c++) o.push(A[r * 3] * B[c] + A[r * 3 + 1] * B[3 + c] + A[r * 3 + 2] * B[6 + c]); return o; }
function at(M, x, y) { var w = M[6] * x + M[7] * y + M[8]; return [(M[0] * x + M[1] * y + M[2]) / w, (M[3] * x + M[4] * y + M[5]) / w]; }
// screen pixels -> clip space
function clip() { return [2 / cw, 0, -1, 0, -2 / ch, 1, 0, 0, 1]; }
// camera-picture pixels -> screen pixels (the picture covers the screen, centred)
function fit() { var k = Math.max(cw / pw, ch / ph); return [k, 0, (cw - pw * k) / 2, 0, k, (ch - ph * k) / 2, 0, 0, 1]; }
// unit square -> four screen points (top-left, top-right, bottom-right, bottom-left)
function square(q) {
    var x0 = q[0], y0 = q[1], x1 = q[2], y1 = q[3], x2 = q[4], y2 = q[5], x3 = q[6], y3 = q[7];
    var a = x1 - x2, b = x3 - x2, c = x0 - x1 + x2 - x3, d = y1 - y2, e = y3 - y2, f = y0 - y1 + y2 - y3, D = a * e - b * d;
    var g = (c * e - b * f) / D, h = (a * f - c * d) / D;
    return [x1 - x0 + g * x1, x3 - x0 + h * x3, x0, y1 - y0 + g * y1, y3 - y0 + h * y3, y0, g, h, 1];
}

// Where the video goes on the print, raised by `lift` (in poster widths) towards the viewer.
function cardMatrix(it, H, lift) {
    var r = it.rect, W = it.tw, X = (r.x - r.w / 2 + 0.5) * W, Y = it.th / 2 - (r.y + r.h / 2) * W;
    var M = H;
    if (lift > 0.0005) {
        // approximate camera (a phone's main camera sees about 65 degrees along its long side)
        var f = 0.78 * Math.max(pw, ph), cx = pw / 2, cy = ph / 2;
        var a = [(H[0] - cx * H[6]) / f, (H[3] - cy * H[6]) / f, H[6]], b = [(H[1] - cx * H[7]) / f, (H[4] - cy * H[7]) / f, H[7]];
        var s = Math.sqrt(Math.hypot(a[0], a[1], a[2]) * Math.hypot(b[0], b[1], b[2])) || 1;
        var n = [(a[1] * b[2] - a[2] * b[1]) / s, (a[2] * b[0] - a[0] * b[2]) / s, (a[0] * b[1] - a[1] * b[0]) / s], z = -lift * W;
        M = [H[0], H[1], H[2] + z * (f * n[0] + cx * n[2]), H[3], H[4], H[5] + z * (f * n[1] + cy * n[2]), H[6], H[7], H[8] + z * n[2]];
    }
    return mul(fit(), mul(M, [r.w * W, 0, X, 0, r.h * W, Y, 0, 0, 1]));
}
function cornersOf(M) { return [].concat(at(M, 0, 0), at(M, 1, 0), at(M, 1, 1), at(M, 0, 1)); }

// ------------------------------------------------------------------ what is happening now

var cur = null;                 // the poster whose video is showing
var mode = 'idle';              // idle | card | float | return
var pose = null;                // its latest H
var blend = 0, fade = 0, closing = false, needLoss = false, from = null, reveal = 0;
var drift = [0, 0, 0, 0], shownD = [0, 0, 0, 0], vel = [0, 0, 0, 0];

function ease(t) { return t < 0.5 ? 4 * t * t * t : 1 - Math.pow(-2 * t + 2, 3) / 2; }
function soft(v, l) { var x = v / l; return l * x / Math.sqrt(1 + x * x); }
function damp(i, st, dt) {      // critically damped spring
    var w = 2 / st, x = w * dt, e = 1 / (1 + x + 0.48 * x * x + 0.235 * x * x * x), c = shownD[i] - drift[i], t = (vel[i] + w * c) * dt;
    vel[i] = (vel[i] - w * t) * e; shownD[i] = drift[i] + (c + t) * e;
}

function centreCorners(it) {
    var asp = it.rect.w / it.rect.h, w = cw * opt.fill, h = w / asp, mh = ch * Math.min(opt.fill, 0.8);
    if (h > mh) { h = mh; w = h * asp; }
    var ax = soft(shownD[0], cw * 0.38), ay = soft(shownD[1], ch * 0.38), r = soft(shownD[2], 0.5), z = Math.exp(soft(shownD[3], 0.45));
    var F = ch * 1.1, yaw = ax / F * 0.9, pit = -ay / F * 0.9, c = Math.cos(r), s = Math.sin(r), out = [];
    [[-1, -1], [1, -1], [1, 1], [-1, 1]].forEach(function (q) {
        var x = q[0] * w / 2 * z, y = q[1] * h / 2 * z, X = c * x - s * y, Y = s * x + c * y;
        var Z = X * Math.sin(yaw) - Y * Math.sin(pit); X *= Math.cos(yaw); Y *= Math.cos(pit);
        var p = F / (F + Z); out.push(cw / 2 + ax + X * p, ch / 2 + ay + Y * p);
    });
    return out;
}

function begin(it) {
    if (cur && cur !== it) stop(cur);
    cur = it; reveal = 0; fade = 1; closing = false; blend = 0;
    if (!opt.resume || it.ended) { try { it.video.currentTime = 0; } catch (e) {} it.ended = false; it.time = 0; }
    play(it);
    setCta(it);
}
function stop(it) { it.video.pause(); it.video.muted = true; }
function toFloat() {
    if (mode === 'idle') return;
    if (mode === 'card') { from = pose ? cornersOf(cardMatrix(cur, pose, lift(cur))) : null; blend = 0; drift = [0, 0, 0, 0]; shownD = [0, 0, 0, 0]; vel = [0, 0, 0, 0]; }
    mode = 'float'; ui('floating', true);
}
function endFloat() { if (mode === 'float' || mode === 'return') { closing = true; needLoss = true; } }
function idle() { if (cur) stop(cur); cur = null; mode = 'idle'; closing = false; ui('floating', false); setCta(null); scanning(true); }
function lift(it) { return (it.pop || 0) * ease(Math.min(1, reveal)); }

function onPose(r) {
    stats.poses++; stats.ms = r.ms; stats.status = r.status; stats.inliers = r.inliers; stats.score = r.score;
    var it = r.id != null ? byId[r.id] : null;
    if (r.status === 'tracked') slowTrack += (r.ms - slowTrack) * 0.05;
    else if (r.ms > 8) slowSearch += (r.ms - slowSearch) * 0.15;        // the quick ones are skipped looks, see `every`
    // Changing size makes the tracker look for the poster afresh, so never while a video sits on it.
    if (LONG > SMALL && (mode === 'idle' || mode === 'float') && (slowSearch > 140 || slowTrack + grabMs > 30)) { LONG = SMALL; note('slow phone: smaller tracking picture'); }
    if (r.status === 'tracked') {
        stats.track++;
        if (needLoss && cur === null && it === lastSeen) return;
        if (closing && !needLoss && it === cur) { closing = false; fade = 1; }     // it came back while fading
        if (cur !== it || mode === 'idle') {
            stats.found++; log('arImageFound', [it.id]); navigator.vibrate && started && tryVibrate();
            begin(it); mode = 'card'; scanning(false);
        } else if (mode === 'float' && !closing && opt.play !== 'centre') { mode = 'return'; log('arImageFound', [it.id]); }
        lastSeen = it; pose = r.H; stats.H = r.H; stats.id = it.id;
        if (opt.play === 'centre' && mode === 'card' && it.hasPicture) toFloat();
    } else if (r.status === 'coasting' && it === cur) {
        pose = r.H; stats.H = r.H;
    } else {
        needLoss = false; stats.H = null;
        if ((mode === 'card' || mode === 'return') && !closing) {
            stats.lost++; log('arImageLost', [cur.id]);
            if (opt.keepPlaying || opt.play === 'centre') { if (cur.hasPicture) toFloat(); else idle(); }
            else { mode = 'card'; closing = true; }
        }
    }
    if (mode === 'float' && opt.follow > 0) {
        var k = Math.max(cw / pw, ch / ph) * ph, f = r.flow;
        drift[0] += f[0] * k * opt.follow; drift[1] += f[1] * k * opt.follow; drift[2] += f[2] * opt.follow; drift[3] += f[3] * opt.depth;
    }
}
var lastSeen = null;
function tryVibrate() { try { navigator.vibrate(12); } catch (e) {} }

// ------------------------------------------------------------------ frame loop

// Goes up by one for every new picture of a video. A 30-pictures-a-second camera on a 60 Hz screen
// would otherwise be measured and copied twice, which only warms the phone.
function Pictures(v) {
    this.v = v; this.n = 1; this.at = 0; this.t = -1; var me = this;
    if (v.requestVideoFrameCallback) (function next() { v.requestVideoFrameCallback(function (now) { me.n++; me.at = now; me.t = v.currentTime; next(); }); })();
}
Pictures.prototype.count = function (now) {
    // no such reports, or they stopped although the video moves on: go by its clock
    if (this.v.currentTime !== this.t && now - this.at > 200) { this.t = this.v.currentTime; this.n++; }
    return this.n;
};
var camPics = new Pictures(cam), dirty = true;

var camSeen = 0, lastT = 0, fpsN = 0, fpsT = 0;

function tick(now) {
    requestAnimationFrame(tick);
    var dt = Math.min(0.1, (now - lastT) / 1000 || 0.016); lastT = now;
    if (++fpsN && now - fpsT > 1000) { stats.fps = Math.round(fpsN * 1000 / (now - fpsT)); fpsN = 0; fpsT = now; if (DEBUG) debug(); }
    if (gl.isContextLost()) return;
    if (busy && now - sentAt > 3000) { note('tracker silent, restarting it'); handOff(); startWorker(); }

    var locked = mode === 'card' || mode === 'return';
    if (cam.readyState >= 2 && cam.videoWidth && camPics.count(now) !== camSeen) {
        if (!busy && ready === items.length) { camSeen = camPics.n; sendFrame(now, locked); if (!locked) dirty = true; }
        else if (!locked) { camSeen = camPics.n; upload(camTex[shown], cam); dirty = true; }
    }
    step(dt, now);
    // nothing new to show: leave the last picture up
    if (dirty || mode === 'float' || mode === 'return' || closing || (cur && (reveal < 1 || cur.wrap > 0))) { dirty = false; render(); stats.draws = (stats.draws || 0) + 1; }
}

// Shrinking the camera picture is the heaviest step. The tracker's thread can do it, which leaves this
// one free to draw. Older phones cannot, or could hand over a turned picture, so for the first pictures
// both ways are compared, and it is only used when they agree.
var hand = { on: false, good: 0, bad: 0, slow: 0, left: 0 };
function handReset() { hand.on = false; hand.good = hand.bad = hand.slow = 0; hand.left = window.OffscreenCanvas && window.createImageBitmap ? 40 : 0; }
function handOff() { hand.on = false; hand.left = 0; }
handReset();

function sendFrame(now, locked) {
    var k = LONG / Math.max(cam.videoWidth, cam.videoHeight), w = Math.round(cam.videoWidth * k / 2) * 2, h = Math.round(cam.videoHeight * k / 2) * 2;
    if (w !== pw || h !== ph) { pw = grab.width = w; ph = grab.height = h; handReset(); worker.postMessage({ type: 'reset' }); }
    var W = worker, px = null, small = null, msg = { type: 'frame', w: w, h: h, time: now, seq: ++seq, every: mode === 'float' ? 2 : 1 };
    if (hand.on || hand.left > 0) {
        hand.left--;
        try { small = createImageBitmap(cam, { resizeWidth: w, resizeHeight: h }); } catch (e) { handOff(); }
    }
    if (!hand.on) {
        var t0 = performance.now();
        g2.drawImage(cam, 0, 0, w, h);
        msg.rgba = px = g2.getImageData(0, 0, w, h).data.buffer;
        grabMs += (performance.now() - t0 - grabMs) * 0.1;
    }
    upload(camTex[locked ? 1 - shown : shown], cam);        // shown together with its own pose, see onmessage
    busy = true; sentAt = now; pending = locked;
    if (!small) { W.postMessage(msg, [px]); return; }
    small.then(function (b) {
        if (worker !== W) { b.close(); return; }
        msg.bitmap = b; W.postMessage(msg, px ? [px, b] : [b]);
    }, function () {
        handOff(); if (worker !== W) return;
        if (px) W.postMessage(msg, [px]); else { busy = false; pending = false; }
    });
}
function handAnswer(m) {
    if (m.same != null && hand.left > 0 && !hand.on) {
        if (m.same < 0.97) { hand.good = 0; if (++hand.bad > 3) { handOff(); note('camera pictures stay on the page (' + m.same.toFixed(2) + ')'); } }     // once can be chance: the camera moved on in between
        else if (++hand.good >= 5) hand.on = true;
    }
    if (hand.on && m.grab != null) { grabMs += (m.grab - grabMs) * 0.1; if (m.grab > 25 && ++hand.slow > 20) handOff(); }
    stats.hand = hand.on;
}
var pending = false;

function step(dt, now) {
    var it = cur; if (!it) return;
    var v = it.video;
    if (v.readyState >= 2 && !v.seeking && it.pics.count(now) !== it.frame) {
        // started over: keep the last picture and let it melt into the first one
        if (it.hasPicture && v.currentTime < it.time - 0.5) { var o = it.last; it.last = it.tex; it.tex = o; it.wrap = 1; }
        it.frame = it.pics.n; it.time = v.currentTime; dirty = true;
        if (upload(it.tex, v)) it.hasPicture = true;
        if (opt.play === 'centre' && mode === 'card') toFloat();
    }
    if (it.hasPicture) reveal = Math.min(1, reveal + dt / 0.45);
    if (it.wrap > 0) { it.wrap = Math.max(0, it.wrap - dt / 0.4); dirty = true; }
    if (mode === 'float') blend = Math.min(1, blend + dt / opt.glide);
    if (mode === 'return') { blend = Math.max(0, blend - dt / opt.glide); if (blend <= 0 && !closing) { mode = 'card'; ui('floating', false); } }
    if (closing) { fade = Math.max(0, fade - dt / 0.25); if (fade <= 0) idle(); }
    var keep = Math.exp(-dt / opt.recentre);
    for (var i = 0; i < 4; i++) { drift[i] *= keep; damp(i, Math.max(0.02, opt.smooth), dt); }
}

function render() {
    gl.viewport(0, 0, canvas.width, canvas.height);
    var C = clip();
    gl.disable(gl.BLEND);
    if (pw) { var F = fit(); draw('camera', mul(C, mul(F, [pw, 0, 0, 0, ph, 0, 0, 0, 1])), camTex[shown]); }
    else { gl.clearColor(0.03, 0.03, 0.03, 1); gl.clear(gl.COLOR_BUFFER_BIT); }
    var it = cur; if (!it || !it.hasPicture || !pw) return;
    gl.enable(gl.BLEND);

    var up = lift(it), k = ease(blend), M, lay = it.mode;
    if (mode === 'card') M = cardMatrix(it, pose, up);
    else {
        var a = mode === 'return' ? cornersOf(cardMatrix(it, pose, up)) : from, b = centreCorners(it), q = [];
        a = a || b; for (var i = 0; i < 8; i++) q.push(a[i] + (b[i] - a[i]) * k);
        M = square(q);
    }
    var see = fade * ease(reveal), solid = lay === 'normal', W = it.rect.w, H = it.rect.h, s = Math.min(W, H);
    if (k > 0 && opt.dim > 0) draw('flat', [2, 0, -1, 0, -2, 1, 0, 0, 1], null, null, { c: [0, 0, 0, opt.dim * k * fade * (solid ? 1 : 0.7)] });
    if (k > 0 && solid && opt.glow > 0) {
        gl.disable(gl.BLEND); gl.bindFramebuffer(gl.FRAMEBUFFER, glowFbo); gl.viewport(0, 0, 8, 8);
        draw('shrink', [2, 0, -1, 0, 2, -1, 0, 0, 1], it.tex, it);
        gl.bindFramebuffer(gl.FRAMEBUFFER, null); gl.viewport(0, 0, canvas.width, canvas.height); gl.enable(gl.BLEND);
        var g = opt.glowSize; draw('glow', mul(C, mul(M, [g, 0, (1 - g) / 2, 0, g, (1 - g) / 2, 0, 0, 1])), glowTex, null, { o: opt.glow * k * see });
    }
    if (lay === 'packed' && up > 0.001 && k < 1 && mode !== 'float') draw('shadow', mul(C, cardMatrix(it, pose, 0)), it.tex, it, { o: 0.42 * see * (1 - k) });
    // a hair of softness on the print hides the seam; wider while floating
    var ed = solid ? s * (0.012 + (opt.softEdge - 0.012) * k) : 0;
    // size on the screen: at least a pixel and a half of softness against stair-steps, and see `tap`
    var q0 = at(M, 0, 0), q1 = at(M, 1, 0), q2 = at(M, 0, 1), sw = Math.hypot(q1[0] - q0[0], q1[1] - q0[1]) || 1, sh = Math.hypot(q2[0] - q0[0], q2[1] - q0[1]) || 1;
    var far = Math.min(it.video.videoWidth * it.col[2] / sw, it.video.videoHeight * it.col[3] / sh);
    var how = { o: see, e: [Math.max(ed / W, 1.5 / sw), Math.max(ed / H, 1.5 / sh)], n: far > 1.3 ? [1 / sw, 1 / sh] : null };
    draw(lay, mul(C, M), it.tex, it, how);
    if (it.wrap > 0) { how.o = see * ease(it.wrap); draw(lay, mul(C, M), it.last, it, how); }
}

function resize() {
    var r = Math.min(window.devicePixelRatio || 1, 2);
    var w = Math.max(1, Math.round(innerWidth * r)), h = Math.max(1, Math.round(innerHeight * r));
    if (w === cw && h === ch && canvas.width === w) return;
    if (from) for (var i = 0; i < 8; i += 2) { from[i] *= w / cw; from[i + 1] *= h / ch; }
    cw = canvas.width = w; ch = canvas.height = h; dirty = true;
}

// ------------------------------------------------------------------ tracker worker

function startWorker() {
    if (worker) worker.terminate();
    ready = 0; busy = false; pending = false;
    worker = new Worker(CFG.tracker || 'tracker.js');
    worker.onerror = function (e) { note('worker ' + (e.message || 'failed to load')); };
    worker.onmessage = function (e) {
        var m = e.data;
        if (m.type === 'ready') { ready++; if (stats.features == null) stats.features = m.info.features; if (ready === items.length) { stats.state = 'ready'; progress(); } }
        else if (m.type === 'pose') { busy = false; dirty = true; if (pending) { shown = 1 - shown; pending = false; } handAnswer(m); if (m.w === pw && m.h === ph) onPose(m); }
        else if (m.type === 'error') { busy = false; pending = false; handOff(); note(m.message); }
    };
    items.forEach(function (it) {
        if (it.pixels) worker.postMessage({ type: 'target', id: it.id, rgba: it.pixels.slice(0), w: it.tw, h: it.th });
    });
}

function loadTarget(it) {
    return new Promise(function (ok, no) {
        var i = new Image(); i.crossOrigin = 'anonymous';
        i.onload = function () {
            var k = Math.min(1, 512 / Math.max(i.width, i.height)), c = document.createElement('canvas');
            it.tw = c.width = Math.round(i.width * k); it.th = c.height = Math.round(i.height * k);
            var x = c.getContext('2d'); x.imageSmoothingQuality = 'high'; x.drawImage(i, 0, 0, c.width, c.height);
            it.pixels = x.getImageData(0, 0, c.width, c.height).data.buffer; ok();
        };
        i.onerror = function () { no(new Error('Could not load ' + it.image)); };
        i.src = it.image;
    });
}

// ------------------------------------------------------------------ video + sound

function makeVideo(it) {
    var v = it.video = document.createElement('video'), s = it.src;
    v.setAttribute('playsinline', ''); v.setAttribute('webkit-playsinline', ''); v.playsInline = true;
    v.crossOrigin = 'anonymous'; v.preload = items.length > 1 ? 'metadata' : 'auto'; v.loop = opt.loop; v.muted = true; v.className = 'src';
    v.src = s.url;
    v.addEventListener('ended', function () { it.ended = true; if (cur === it && mode === 'float') endFloat(); });
    v.addEventListener('error', function () { note('video ' + s.url + ' error ' + (v.error && v.error.code)); if (started) toast('This video could not be loaded.'); });
    it.pics = new Pictures(v); it.time = 0;
    document.body.appendChild(v); v.load();
    it.mode = s.mode || 'normal'; it.key = s.key === 'blue' ? [0, 0, 1] : [0, 1, 0];
    it.col = [0, 0, 1, 1]; it.alp = [0, 0, 1, 1];
    if (it.mode === 'packed') {
        if (s.layout === 'v') { it.col = [0, 0, 1, 0.5]; it.alp = [0, 0.5, 1, 0.5]; }
        else { it.col = [0, 0, 0.5, 1]; it.alp = [0.5, 0, 0.5, 1]; }
    }
}
function play(it) {
    var v = it.video; v.muted = muted;
    var p = v.play();
    if (p && p.catch) p.catch(function (e) {
        if (e.name === 'AbortError') return;
        // sound was refused: play silently and offer the speaker button
        v.muted = true; muted = true; soundIcon();
        var q = v.play(); if (q && q.catch) q.catch(function () { note('play ' + e.name); toast('Tap the screen to play'); });
    });
    // some browsers pause instead of refusing when sound is not allowed yet
    setTimeout(function () { if (cur === it && v.paused && !it.ended && !closing && !v.muted) { v.muted = muted = true; soundIcon(); var q = v.play(); if (q && q.catch) q.catch(function () {}); } }, 500);
}
// iPhone lets a page play sound later only through elements that were started inside a tap.
function blessVideos() {
    items.forEach(function (it) {
        var v = it.video; v.muted = true;
        var p = v.play(); if (p && p.then) p.then(function () { if (cur !== it) { v.pause(); try { v.currentTime = 0; } catch (e) {} } }, function () {});
    });
}

// ------------------------------------------------------------------ camera

function startCamera() {
    var md = navigator.mediaDevices;
    if (!md || !md.getUserMedia) return Promise.reject({ name: window.isSecureContext === false ? 'Insecure' : 'NoCamera' });
    safe.drop(cam.srcObject);        // let go first: on an iPhone a second request freezes the first picture
    var want = { facingMode: { ideal: 'environment' }, width: { ideal: 1280 }, height: { ideal: 720 }, frameRate: { ideal: 30 } };
    return md.getUserMedia({ audio: false, video: want }).catch(function (e) {
        if (e.name === 'OverconstrainedError' || e.name === 'NotReadableError') return md.getUserMedia({ audio: false, video: { facingMode: 'environment' } });
        throw e;
    }).then(function (s) {
        cam.srcObject = s;
        var t = s.getVideoTracks()[0];
        try { var c = t.getCapabilities && t.getCapabilities(); if (c && c.focusMode && c.focusMode.indexOf('continuous') >= 0) t.applyConstraints({ advanced: [{ focusMode: 'continuous' }] }).catch(function () {}); } catch (e) {}
        return cam.play().catch(function (e) { if (cam.srcObject === s) throw e; });      // replaced by a newer picture: not an error
    });
}
function cameraError(e) {
    var n = e && e.name, t = 'The camera could not be started', b = 'Close other apps that may be using it, then try again.';
    var inApp = /Instagram|FBAN|FBAV|FB_IAB|Line\/|Snapchat|Twitter|TikTok|musical_ly|LinkedInApp|Pinterest/i.test(navigator.userAgent);
    if (inApp && n !== 'Insecure') { t = 'Open this in your browser'; b = 'This app does not let web pages use the camera. Tap the menu (\u22ef) and choose Open in browser.'; }
    else if (n === 'NotAllowedError') { t = 'Camera access is off'; b = 'Allow the camera for this site in your browser settings, then try again.'; }
    else if (n === 'NoCamera') { t = 'Open this in your browser'; b = 'This app cannot use the camera. Open the page in Safari or Chrome.'; }
    else if (n === 'Insecure') { t = 'A secure link is needed'; b = 'The camera only works on addresses that start with https.'; }
    else if (n === 'NotFoundError') { t = 'No camera found'; b = 'Open this page on a phone.'; }
    stats.state = 'camera-error'; note('camera ' + n); log('ar_error', [{ msg: 'camera ' + n }]);
    $('msgT').textContent = t; $('msgB').textContent = b; ui('error', true);
}

// ------------------------------------------------------------------ page

function ui(name, on) { document.body.classList.toggle(name, !!on); }
function note(t) { safe.note(t); stats.errors.push(t); if (stats.errors.length > 20) stats.errors.shift(); console.warn('[AR] ' + t); }
var toastT = 0;
function toast(t) { $('toast').textContent = t; ui('toasting', true); clearTimeout(toastT); toastT = setTimeout(function () { ui('toasting', false); }, 3500); }
function scanning(on) { ui('scanning', on && started); }
function soundIcon() { ui('muted', muted); $('snd').setAttribute('aria-label', muted ? 'Turn sound on' : 'Turn sound off'); }
function progress() { ui('ready', stats.state === 'ready'); $('go').disabled = stats.state !== 'ready'; $('goT').textContent = stats.state === 'ready' ? (CFG.startLabel || 'Start') : 'Loading'; }

var APPS = /(^|\.)(instagram\.com|wa\.me|whatsapp\.com|linkedin\.com|lnkd\.in|youtube\.com|youtu\.be|facebook\.com|fb\.com|fb\.me|m\.me|messenger\.com|twitter\.com|x\.com|t\.me|telegram\.me|tiktok\.com|snapchat\.com|threads\.net|pinterest\.com|spotify\.com|goo\.gl|maps\.google\.com)$/;
function setCta(it) {
    var c = it && it.cta, a = $('cta'); ui('hascta', !!(c && c.url));
    if (!c || !c.url) return;
    a.textContent = c.label || 'Learn more'; a.href = c.url;
    // links an installed app will catch open in this tab, so no empty tab is left behind
    var app = true; try { var u = new URL(c.url, location.href); app = !/^https?:$/.test(u.protocol) || APPS.test(u.hostname); } catch (e) {}
    if (app) { a.removeAttribute('target'); } else { a.target = '_blank'; a.rel = 'noopener'; }
    a.onclick = function () { log('arCtaClick', ['link', c.url]); };
}

var wake = null;
function keepAwake() { try { navigator.wakeLock && navigator.wakeLock.request('screen').then(function (w) { wake = w; }, function () {}); } catch (e) {} }

function start() {
    if (started || stats.state !== 'ready') return;
    started = true; ui('started', true); blessVideos();
    startCamera().then(function () {
        stats.state = 'running'; ui('live', true); scanning(mode === 'idle'); keepAwake(); log('arSessionStart');
    }, function (e) { started = false; ui('started', false); cameraError(e); });
}

function debug() {
    var p = $('dbg'); p.hidden = false;
    p.textContent = stats.state + ' / ' + mode + ' / ' + stats.status + '\n' + stats.fps + ' fps, tracker ' + stats.ms.toFixed(1) + ' ms, points ' + (stats.inliers || 0) +
        '\nshrinking in the ' + (hand.on ? 'background ' : 'page ') + grabMs.toFixed(1) + ' ms\ncamera ' + cam.videoWidth + 'x' + cam.videoHeight + ' -> ' + pw + 'x' + ph + '\nfound ' + stats.found + ', lost ' + stats.lost + '\n' + safe.text();
}

// The phone can take the graphics away while the page is in the background, and does not always give them back.
// Then a new drawing surface is made; the camera, the tracking and the video simply carry on.
var lostAt = 0;
function watchGraphics() {
    var c = canvas;
    c.addEventListener('webglcontextlost', function (e) { e.preventDefault(); lostAt = Date.now(); note('graphics were taken away'); setTimeout(renew, 1200); });
    c.addEventListener('webglcontextrestored', function () { if (c === canvas) { lostAt = 0; setupGL(); note('graphics are back'); } });
}
function renew() {
    if (!lostAt) return;
    if (document.visibilityState === 'hidden') { setTimeout(renew, 500); return; }
    var c = canvas.cloneNode(false); canvas.parentNode.replaceChild(c, canvas); canvas = c; gl = graphics();
    if (!gl || gl.isContextLost()) { safe.restart('no graphics'); return; }
    lostAt = 0; watchGraphics(); setupGL(); note('new drawing surface');
}

function boot() {
    if (/[?&]arslow=1\b/.test(location.search)) LONG = SMALL;      // for trying it out
    if (!gl) { cameraError({ name: 'NoCamera' }); return; }
    items.forEach(function (it, i) { it.id = String(it.id || i); byId[it.id] = it; });
    watchGraphics();
    safe.camera({ video: function () { return cam; }, wanted: function () { return started && stats.state !== 'camera-error'; }, reopen: startCamera });
    safe.state(function (s) { s.mode = mode; s.trk = stats.status; s.ms = +stats.ms.toFixed(1); s.found = stats.found; s.hand = hand.on ? 1 : 0; });
    items.forEach(makeVideo); setupGL(); resize(); soundIcon(); progress();
    addEventListener('resize', resize); addEventListener('orientationchange', function () { setTimeout(resize, 250); });
    $('go').onclick = start;
    $('retry').onclick = function () { ui('error', false); stats.state = 'ready'; start(); };
    $('x').onclick = function () { endFloat(); };
    $('snd').onclick = function () { muted = !muted; soundIcon(); if (cur) { cur.video.muted = muted; if (cur.video.paused) play(cur); } };
    if (!opt.close) $('x').remove();
    document.addEventListener('pointerup', function () { if (cur && cur.video.paused && !cur.ended && mode !== 'idle' && !closing) play(cur); });
    document.addEventListener('visibilitychange', function () {
        if (document.visibilityState === 'hidden') { if (cur) cur.video.pause(); return; }
        if (!started) return;
        sentAt = performance.now(); keepAwake(); if (cur && mode !== 'idle') play(cur);
        if (cam.srcObject) cam.play().catch(function () {});       // ar-safety.js opens it again if that is not enough
    });
    requestAnimationFrame(tick);
    Promise.all(items.map(loadTarget)).then(startWorker).catch(function (e) { note(e.message); $('msgT').textContent = 'The page did not load fully'; $('msgB').textContent = 'Check your connection, then try again.'; $('retry').onclick = function () { location.reload(); }; ui('error', true); });
}
boot();
})();
