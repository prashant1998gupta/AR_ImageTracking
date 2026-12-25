/* AR Safety - notices when the AR has silently frozen, gets it going again, and remembers what happened.
 *
 * iPhones have faults that raise no error, so nothing shows in a log and only a reload helped:
 *   - the camera picture freezes (after a call, Siri, another app, a second camera user). Safari's camera
 *     clock (video.currentTime) runs on regardless, so only the pictures themselves tell the truth
 *   - the graphics are taken away while the page was in the background
 *   - a video is paused by the phone, or says it is playing and does not move
 *   - sound calls (AudioContext.resume, play) that never answer
 * and on every phone the tracker itself can get stuck: it runs out of points and holds the last spot for ever.
 *
 * Works on the Unity page and on the light page. To add it to a build that already exists: copy this file
 * next to its index.html and put  <script src="ar-safety.js"></script>  just before  </body>.
 *
 * What happened: open the page with ?ardebug=1. It shows the last freeze or sudden end too, also after a reload.
 */
(function () {
'use strict';
if (window.ARSafety) return;

var now = function () { return Date.now(); }, born = now();
var DEBUG = /[?&]ardebug=1\b/.test(location.search);
var unityCanvas = document.getElementById('unity-canvas');
var visible = function () { return document.visibilityState !== 'hidden'; };
var shownAt = born, quiet = function () {};

// ------------------------------------------------------------------ the record

var BOX = 'ar_box', LAST = 'ar_last_stop', reports = 0, last = null;
var box = { at: born, start: born, open: true, hidden: false, bad: '', ev: [], st: {} };

function save() { box.at = now(); try { sessionStorage.setItem(BOX, JSON.stringify(box)); } catch (e) {} }
function report(msg, src) {
    if (reports++ > 12) return;
    try { if (window.arAnalytics && window.arAnalytics.track) window.arAnalytics.track('ar_error', { watchdog: 1, msg: String(msg).slice(0, 120), src: String(src || 'ar-safety').slice(0, 120) }); } catch (e) {}
}
function note(text, send) {
    box.ev.push(((now() - born) / 1000).toFixed(1) + 's ' + text); if (box.ev.length > 24) box.ev.shift();
    save(); console.log('[AR-Safety] ' + text); if (send) report(text);
}
function readPrevious() {
    var p = null; try { p = JSON.parse(sessionStorage.getItem(BOX)); last = JSON.parse(localStorage.getItem(LAST)); } catch (e) {}
    if (!p || born - p.at > 864e5) return;
    var ran = Math.round((p.at - p.start) / 1000), how = '';
    if (p.restart) how = 'restarted itself: ' + p.restart;
    else if (p.open && !p.hidden) how = 'the page hung or was closed by the phone';
    else if (!p.open && born - p.at < 15000 && ran > 4) how = 'reloaded by hand' + (p.bad ? ' while: ' + p.bad : '');
    if (!how) return;
    last = { when: new Date(p.at).toLocaleString(), how: how, ran: ran, st: p.st, ev: p.ev };
    try { localStorage.setItem(LAST, JSON.stringify(last)); } catch (e) {}
    setTimeout(function () { report('previous visit: ' + how + ' after ' + ran + ' s', JSON.stringify(p.st).slice(0, 110)); }, 4000);
}
readPrevious(); save();
addEventListener('pagehide', function () { box.open = false; save(); });
addEventListener('pageshow', function (e) { if (e.persisted) { box.open = true; shownAt = now(); save(); } });
document.addEventListener('visibilitychange', function () {
    box.hidden = !visible(); if (visible()) shownAt = lastTick = now();
    note(visible() ? 'back on screen' : 'in the background');
    // carry on at once: a page that sees its video standing still may take it for finished
    if (visible()) setTimeout(function () { vids.forEach(function (v) { if (v.__want && v.paused && !v.ended) { keep(v); resume(v); } }); }, 120);
});

// ------------------------------------------------------------------ telling the visitor

var sign = null, signTap = null;
function show(text, tap) {
    signTap = tap;
    if (!sign) {
        sign = document.createElement('div'); sign.id = 'ar-safety-note';
        sign.style.cssText = 'position:fixed;left:50%;bottom:calc(92px + env(safe-area-inset-bottom));transform:translateX(-50%);background:rgba(8,8,8,.92);color:#fff;' +
            'border:1px solid rgba(255,255,255,.35);border-radius:14px;padding:13px 22px;font:15px -apple-system,Roboto,sans-serif;text-align:center;max-width:80vw;z-index:2147483647;';
        sign.onclick = function (e) { e.stopPropagation(); var t = signTap; if (t) { hide(); t(); } };
        document.body.appendChild(sign);
    }
    sign.textContent = text;
}
function hide() { if (sign) { sign.remove(); sign = null; } }

// A fresh start, at most twice in a row so that it can never go round in circles.
var restarting = false;
function restart(why) {
    if (restarting) return; restarting = true;
    var n = 0; try { n = +sessionStorage.getItem('ar_wd_reloads') || 0; } catch (e) {}
    note('restarting: ' + why, true);
    if (n >= 2) { box.bad = why; save(); show('AR stopped. Tap to start again. If it stays like this, close this tab and open the link again.', function () { try { sessionStorage.removeItem('ar_wd_reloads'); } catch (e) {} location.reload(); }); return; }
    try { sessionStorage.setItem('ar_wd_reloads', String(n + 1)); } catch (e) {}
    box.restart = why; save(); show('Refreshing AR\u2026'); setTimeout(function () { location.reload(); }, 700);
}
setTimeout(function () { try { sessionStorage.removeItem('ar_wd_reloads'); } catch (e) {} }, 300000);

// A promise that is given up on after ms. iPhone calls sometimes never answer.
function limit(p, ms, late) {
    return new Promise(function (ok, no) {
        var over = false, t = setTimeout(function () { over = true; no({ name: 'NoAnswer' }); }, ms);
        Promise.resolve(p).then(function (v) { if (over) { if (late) late(v); return; } clearTimeout(t); ok(v); }, function (e) { clearTimeout(t); no(e); });
    });
}
function drop(stream) { if (stream && stream.getTracks) stream.getTracks().forEach(function (t) { t.onended = null; t.stop(); }); }

// ------------------------------------------------------------------ camera

var cam = null;         // { video, wanted, reopen }
var eye = { el: null, stream: null, at: born, hash: 0, moved: 0, since: born, badAt: 0, tries: 0, busy: false, muteAt: 0 };
var pad = document.createElement('canvas'); pad.width = pad.height = 24;
var pad2 = pad.getContext('2d', { willReadFrequently: true });

function follow(v) {                                   // counts real pictures where the phone reports them
    if (eye.el === v) return; eye.el = v;
    if (v.requestVideoFrameCallback) (function next() { v.requestVideoFrameCallback(function () { if (eye.el !== v) return; eye.at = now(); eye.moved++; next(); }); })();
}
function looked(v) {                                   // and looks at the picture itself where it does not
    try {
        pad2.drawImage(v, 0, 0, 24, 24); var d = pad2.getImageData(0, 0, 24, 24).data, h = 0;
        for (var i = 0; i < d.length; i++) h = (h * 31 + d[i]) | 0;
        if (h !== eye.hash) { eye.hash = h; return true; }
    } catch (e) {}
    return false;
}
function checkCamera(t) {
    if (!cam || !cam.wanted()) { eye.since = eye.at = t; eye.badAt = 0; return; }
    var v = cam.video(), s = v && v.srcObject, track = s && s.getVideoTracks && s.getVideoTracks()[0], bad = '';
    if (v) follow(v);
    if (s !== eye.stream) { eye.stream = s; eye.since = eye.at = t; eye.moved = 0; eye.muteAt = 0; }
    if (s && t - eye.at > 900 && looked(v)) { eye.at = t; eye.moved++; }
    if (track && track.muted) eye.muteAt = eye.muteAt || t; else eye.muteAt = 0;

    if (!s) { if (t - eye.since > (cam.patience || 20000)) bad = 'camera did not start'; }
    else if (!track || track.readyState === 'ended') bad = 'camera was taken away';
    else if (v.paused) bad = 'camera paused';
    else if (eye.muteAt && t - eye.muteAt > (eye.moved > 3 ? 1500 : 9000)) bad = 'camera muted by the phone';
    else if (t - eye.at > 2500 && (eye.moved > 3 || t - eye.since > 9000)) bad = 'camera picture frozen';     // a camera may need seconds for its first picture

    if (!bad) { if (eye.badAt) { note('camera is back'); eye.badAt = 0; hide(); } if (t - eye.since > 4000) eye.tries = 0; box.bad = ''; return; }
    if (eye.busy || (t - shownAt < 2000 && s && track && track.readyState !== 'ended')) return;     // just back on screen: the phone often repairs it itself
    if (!eye.badAt) { eye.badAt = t; note(bad, true); box.bad = bad; save(); }
    if (v && v.paused && s) v.play().catch(quiet);
    if (bad === 'camera paused' && t - eye.badAt < 1800) return;
    if (eye.tries < 2) reopen(bad); else show('Camera paused. Tap to continue.', function () { reopen(bad); });
}
function reopen(why) {
    if (eye.busy) return; eye.busy = true; eye.tries++; note('opening the camera again (' + why + ')');
    var done = function (e) { eye.busy = false; eye.stream = null; if (e) note('camera: ' + (e.name || e)); };
    limit(cam.reopen(), 12000).then(function () { done(); }, done);
}

// ------------------------------------------------------------------ videos

var vids = [], silent = null, proto = HTMLMediaElement.prototype, play0 = proto.play, pause0 = proto.pause;
proto.play = function () {
    if (this.tagName === 'VIDEO' && !this.srcObject && this !== (cam && cam.video())) {
        if (vids.indexOf(this) < 0) vids.push(this);
        this.__want = true; this.__okAt = now(); this.__step = 0;
    }
    return play0.apply(this, arguments);
};
proto.pause = function () { this.__want = false; return pause0.apply(this, arguments); };       // the page asked; the phone does not

function resume(v) {
    var p = v.play(); if (!p || !p.catch) return;
    p.catch(function (e) {
        if (e && e.name !== 'NotAllowedError') return;
        silent = v.muted ? silent : v; v.muted = true;                    // not allowed with sound: on with the picture, sound at the next tap
        v.play().catch(function () { silent = silent || v; });
    });
}
function reload(v) {
    var at = v.currentTime; v.__reloads = (v.__reloads || 0) + 1; v.__stuck = 0;
    v.addEventListener('loadedmetadata', function () { try { v.currentTime = at; } catch (e) {} resume(v); }, { once: true });
    v.load();
}
function checkVideos(t, gap) {
    for (var i = vids.length - 1; i >= 0; i--) {
        var v = vids[i];
        if (!v.src && !v.currentSrc || v.getAttribute('src') === '') { vids.splice(i, 1); forget(v); continue; }
        if (!v.__want || v.ended) { v.__okAt = t; continue; }
        if (v.currentTime !== v.__ct) { v.__ct = v.currentTime; if (v.__step) note('video is moving again'); v.__okAt = t; v.__step = v.__stuck = 0; continue; }
        var still = t - v.__okAt; if (t - shownAt < 600) { v.__okAt = Math.max(v.__okAt, t - 900); }
        if (v.paused) { if (still > 700 && v.__step < 6) { if (!v.__step) note('video was paused by the phone', true); v.__step++; keep(v); resume(v); } continue; }
        // Adds up while it should be moving, also when the picture is lost and found again in between.
        v.__stuck = (v.__stuck || 0) + Math.min(gap, 1200);
        if (v.readyState < 3) { if (v.__stuck > 10000 && (v.__reloads || 0) < 3) { note('video got no data for 10 s, loading it again', true); reload(v); } continue; }
        if (v.__stuck > 2500 && v.__step < 1) { note('video says it plays but stands still', true); v.__step = 1; try { v.currentTime = v.currentTime + 0.02; } catch (e) {} v.__ct = v.currentTime; }
        else if (v.__stuck > 5000 && (v.__reloads || 0) < 3) { note('video still stands still, loading it again'); reload(v); }
    }
}
function keep(v) { var s = v.__step, o = v.__okAt; Promise.resolve().then(function () { v.__step = s; v.__okAt = o; }); }
function forget(v) { var l = window.trackedContentVideos, i = l && l.indexOf ? l.indexOf(v) : -1; if (i >= 0) l.splice(i, 1); }   // or the phone keeps its memory
function onTap() {
    if (silent) { var v = silent; silent = null; if (v.__want) { v.muted = false; resume(v); } }
}
document.addEventListener('touchend', onTap, true); document.addEventListener('click', onTap, true);

// ------------------------------------------------------------------ once a second

var lastTick = now(), frames = 0, fps = 0, extra = null, checks = [];
(function count() { frames++; requestAnimationFrame(count); })();
function mb(n) { return Math.round(n / 1048576); }
function tick() {
    var t = now(), gap = t - lastTick; lastTick = t;
    if (!visible()) { frames = 0; return; }
    fps = Math.round(frames * 1000 / gap); frames = 0;
    if (gap > 3500 && t - shownAt > gap) note('the page stood still for ' + (gap / 1000).toFixed(1) + ' s', true);
    try { checkCamera(t); checkVideos(t, gap); checks.forEach(function (f) { f(t, gap); }); } catch (e) { console.warn('[AR-Safety]', e); }
    var p = null; vids.forEach(function (v) { if (v.__want) p = v; });
    var st = box.st; st.up = Math.round((t - born) / 1000); st.fps = fps; st.cam = eye.stream ? ((t - eye.at) / 1000).toFixed(1) + 's old' : 'none';
    st.vid = p ? (p.paused ? 'paused ' : 'playing ') + p.currentTime.toFixed(1) : 'none'; st.videos = vids.length;
    if (performance.memory) st.js = mb(performance.memory.usedJSHeapSize);
    if (extra) extra(st);
    if (st.up % 2 === 0) save();
    if (panel) panel.textContent = text();
}
setInterval(tick, 1000);

function text() {
    var s = Object.keys(box.st).map(function (k) { return k + ' ' + box.st[k]; }).join(', ');
    return 'SAFETY ' + s + '\n' + box.ev.slice(-5).join('\n') +
        (last ? '\nLAST TIME ' + last.when + ': ' + last.how + ' after ' + last.ran + ' s\n  ' + JSON.stringify(last.st).replace(/["{}]/g, '') + '\n  ' + (last.ev || []).slice(-6).join('\n  ') : '\nno earlier stop on record');
}
var panel = null;
function makePanel() {
    panel = document.createElement('pre');
    panel.style.cssText = 'position:fixed;left:6px;bottom:calc(6px + env(safe-area-inset-bottom));margin:0;background:rgba(0,0,0,.76);color:#fd9;font:10px/1.35 ui-monospace,Menlo,monospace;' +
        'padding:6px 8px;border-radius:8px;z-index:2147483645;pointer-events:none;max-width:92vw;white-space:pre-wrap;';
    document.body.appendChild(panel);
}

window.ARSafety = {
    note: note, restart: restart, limit: limit, drop: drop, text: text, show: show, hide: hide,
    camera: function (c) { cam = c; },
    state: function (f) { extra = f; },
    pictureAge: function () { return now() - eye.at; }
};

// ------------------------------------------------------------------ the Unity page

if (!unityCanvas) return;
if (DEBUG) makePanel();

var opening = 0;
cam = {
    patience: 25000,
    video: function () { return document.getElementById('webcam-video'); },
    wanted: function () { return !!window.unityInstance && !(window.arCamera && window.arCamera.cameraPaused && window.arCamera.isCameraStarted); },
    reopen: function () {
        var v = document.getElementById('webcam-video'), my = ++opening, first = !(window.arCamera && window.arCamera.isCameraStarted);
        drop(v.srcObject); drop(window.webcamStream);                      // first let go: a second request would freeze the first
        return limit(navigator.mediaDevices.getUserMedia(window.WEBCAM_SETTINGS || { video: { facingMode: 'environment' }, audio: false }), 9000, drop).then(function (s) {
            if (my !== opening) { drop(s); return; }
            window.webcamStream = s;
            if (first) { window.requestingForPermissions = false; return window.StartWebcam && window.StartWebcam(); }
            v.srcObject = s; return limit(v.play(), 4000);
        });
    }
};

// "Enable sound": everything happens inside the tap and nothing is waited for, so the cover always goes away.
window.OnUserTapEnableSound = function () {
    var v = window.currentSoundUnlockVideo; if (!v) return;
    var key = window.GetVideoTargetKey ? window.GetVideoTargetKey(v) : '';
    if (key && window.__AR_TARGET_SOUND_UNLOCKS) window.__AR_TARGET_SOUND_UNLOCKS[key] = true;
    window.currentSoundUnlockVideo = null;
    window.__AR_SOUND_UNLOCK_SERIAL = (window.__AR_SOUND_UNLOCK_SERIAL || 0) + 1;
    try { var a = window.UnlockMediaPlayback && window.UnlockMediaPlayback(); if (a && a.catch) a.catch(quiet); } catch (e) {}
    try { v.muted = v.defaultMuted = false; v.volume = 1; resume(v); } catch (e) { note('sound: ' + e.message); }
    var b = document.getElementById('soundUnlockButton'); if (b) b.disabled = false;
    if (window.HideSoundUnlockPrompt) window.HideSoundUnlockPrompt();
};
checks.push(function () {                              // a cover that no longer belongs to a video
    var d = document.getElementById('soundUnlockDiv');
    if (d && d.style.display !== 'none' && !window.currentSoundUnlockVideo) { d.style.display = 'none'; note('sound cover was left over'); }
});

// Unity cannot rebuild its graphics when the phone takes them away: start afresh, once it is on screen.
var lost = false;
unityCanvas.addEventListener('webglcontextlost', function () { lost = true; box.bad = 'graphics were taken away'; note(box.bad, true); });
checks.push(function (t) { if (lost && t - shownAt > 300) restart('graphics were taken away'); });

// Is Unity still drawing? An engine that stopped leaves its last picture up.
var draws = 0, seenDraws = 0, drawAt = 0, hooked = false;
checks.push(function (t, gap) {
    if (!hooked && window.unityInstance) {
        hooked = true; var gl = unityCanvas.getContext('webgl2') || unityCanvas.getContext('webgl');
        if (gl) ['clear', 'clearBufferfv', 'drawElements', 'drawArrays'].forEach(function (n) { var f = gl[n]; if (f) gl[n] = function () { draws++; return f.apply(gl, arguments); }; });
    }
    if (draws !== seenDraws || fps < 2 || gap > 3000 || t - shownAt < 3000) { seenDraws = draws; drawAt = t; return; }
    if (draws > 200 && t - drawAt > 8000) restart('the engine stopped drawing');
});

// ---- less work for the phone ----
// The camera script starts its timer twice: once when the settings arrive and again when the camera starts, and
// the first is never stopped. Every round of tracking was done twice. Before the camera runs, only note the rate.
var ac = window.arCamera;
if (ac && ac.setFramerate) {
    var setRate = ac.setFramerate;
    ac.setFramerate = function (n) { if (!ac.isCameraStarted) { ac.FRAMERATE = n; return; } return setRate.apply(ac, arguments); };
}
// A 3x screen has 9 pixels for every point; at 2x nobody sees the difference and the phone draws less than half.
var create = window.createUnityInstance;
if (create) window.createUnityInstance = function (c, config, progress) {
    if (config && !config.devicePixelRatio && window.devicePixelRatio > 2) config.devicePixelRatio = 2;
    return create.call(window, c, config, progress);
};
// The tracker makes working objects in every round and never gives them back, so its memory only ever fills up.
// These are the ones it uses inside one round only (checked one by one); they are returned when the round is over.
var spare = [], tidy = false, freed = 0, flow = false;
function free(o) { try { if (o && o.delete && !(o.isDeleted && o.isDeleted())) { o.delete(); freed++; } } catch (e) {} }
function wrap(o, name, make) {
    var f = o && o[name]; if (typeof f !== 'function') return; var w = make(f);
    Object.getOwnPropertyNames(f).forEach(function (k) { if (!/^(length|name|prototype|arguments|caller)$/.test(k)) w[k] = f[k]; });
    try { o[name] = w; } catch (e) {}
}
function keepTidy() {
    var cv = window.cv, k = window.iTracker; if (tidy || !cv || !cv.Mat || !k || !k.update) return; tidy = true;
    wrap(cv, 'calcOpticalFlowPyrLK', function (f) { return function () { var r = f.apply(this, arguments); spare.push(arguments[4], arguments[5]); flow = true; return r; }; });
    if (cv.KeyPointVector) cv.KeyPointVector = new Proxy(cv.KeyPointVector, { construct: function (T, a) { var o = Reflect.construct(T, a, T); if (flow) { flow = false; spare.push(o); } return o; } });   // the points the flow has just found
    wrap(cv.Mat.prototype, 'inv', function (f) { return function () { var r = f.apply(this, arguments); spare.push(r); return r; }; });
    wrap(cv, 'solvePnP', function (f) { return function () { var r = f.apply(this, arguments); spare.push(arguments[4]); return r; }; });
    var M = cv.BFMatcher && cv.BFMatcher.prototype, V = cv.DMatchVectorVector && cv.DMatchVectorVector.prototype;
    while (M && !Object.prototype.hasOwnProperty.call(M, 'knnMatch') && M !== Object.prototype) M = Object.getPrototypeOf(M);
    if (M && M !== Object.prototype) wrap(M, 'knnMatch', function (f) { return function () { var r = f.apply(this, arguments); spare.push(arguments[2]); return r; }; });
    if (V) wrap(V, 'get', function (f) { return function () { var r = f.apply(this, arguments); spare.push(r); return r; }; });
    wrap(k, 'update', function (f) { return function () {
        var ok = false;
        try { var r = f.apply(this, arguments); ok = true; return r; }
        finally { flow = false; while (spare.length) free(spare.pop()); if (ok) failed = 0; else if (++failed >= 5) lookAgain(this); }
    }; });
}
// When the tracker runs out of points to follow, every later round fails and it never says "lost": the AR stays
// stuck where it was, although the camera runs on. Telling it to stop reports "lost", and then it searches afresh.
var failed = 0, letGo = 0;
function lookAgain(k) {
    failed = 0; if (!k.isStarted || !k.targetsInScene) return;
    var wanted = k.targetsInScene.join(','), name = k.TRACKER_NAME;
    try { k.stopTracker(); } catch (e) {}
    k.startTracker(wanted, name);
    if (!letGo++) note('tracker was stuck, looking for the picture again', true);
}
checks.push(keepTidy);

extra = function (st) {
    var c = window.arCamera, k = window.iTracker, u = window.unityInstance;
    st.trk = k ? (k.isStarted ? 'on' : 'off') : '-';
    try { if (u && u.Module && u.Module.HEAPU8) st.unityMB = mb(u.Module.HEAPU8.length); } catch (e) {}
    try { if (window.cv && window.cv.HEAPU8) st.cvMB = mb(window.cv.HEAPU8.length); } catch (e) {}
    st.freed = freed; st.letgo = letGo; st.px = unityCanvas.width + 'x' + unityCanvas.height;
};
})();
