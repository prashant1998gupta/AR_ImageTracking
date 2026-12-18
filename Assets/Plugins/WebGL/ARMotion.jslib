// Phone-motion feed for ARDetachedVideoView (the floating "keep watching" video).
//
// Accumulates how the phone has moved between reads. Unity reads and clears it once per frame.
//
//   axis 0 = turn about the screen's right axis   (phone tips up / down)      radians
//   axis 1 = turn about the screen's up axis      (phone turns left / right)  radians
//   axis 2 = turn about the axis out of the screen (phone rolls)              radians
//   axis 3 = slide to the screen's right          metres (approximate)
//   axis 4 = slide to the screen's top            metres (approximate)
//   axis 5 = slide toward the viewer              metres (approximate)
//
// Turning comes from the device-orientation sensor: each reading is turned into a rotation and
// compared with the previous one, which gives the exact turn on all three axes whichever way
// the phone is held. Sliding comes from the accelerometer, integrated with a quick fade so that
// sensor noise cannot build up into drift; it is a feel effect, not a measurement.
//
// Android needs no permission. iOS only delivers motion after the user allows it in a system
// dialog ("... Would Like to Access Motion and Orientation"); a web page cannot skip or
// pre-approve that. So on iOS nothing is requested unless ARMotion_Start(1) is used, in which
// case the dialog appears on the first tap. With ARMotion_Start(0) iOS simply gets no motion.
mergeInto(LibraryManager.library, {

  ARMotion_Start: function (askOnIOS) {
    if (window.__arMotion) return;
    var m = window.__arMotion = {
      v: [0, 0, 0, 0, 0, 0], live: false,
      q: null,                        // previous orientation
      vel: [0, 0, 0], lastT: 0        // sliding speed, last accelerometer time
    };
    var D2R = Math.PI / 180;
    var isIOS = typeof DeviceMotionEvent !== 'undefined' &&
                typeof DeviceMotionEvent.requestPermission === 'function';

    var mul = function (a, b) {       // quaternions as [x, y, z, w]
      return [
        a[3] * b[0] + a[0] * b[3] + a[1] * b[2] - a[2] * b[1],
        a[3] * b[1] - a[0] * b[2] + a[1] * b[3] + a[2] * b[0],
        a[3] * b[2] + a[0] * b[1] - a[1] * b[0] + a[2] * b[3],
        a[3] * b[3] - a[0] * b[0] - a[1] * b[1] - a[2] * b[2]
      ];
    };

    var screenAngle = function () {
      var a = (screen.orientation && typeof screen.orientation.angle === 'number')
                ? screen.orientation.angle : (window.orientation || 0);
      return ((a % 360) + 360) % 360;
    };

    // Device x/y -> screen x/y, for when the page is shown in landscape.
    var toScreen = function (x, y) {
      var a = screenAngle();
      if (a === 90)  return [-y,  x];
      if (a === 180) return [-x, -y];
      if (a === 270) return [ y, -x];
      return [x, y];
    };

    var onOrientation = function (e) {
      if (e.alpha === null || e.beta === null || e.gamma === null) return;
      var ha = e.alpha * D2R * 0.5, hb = e.beta * D2R * 0.5, hg = e.gamma * D2R * 0.5;
      // Device orientation is defined as: turn about Z by alpha, then X by beta, then Y by gamma.
      var q = mul(mul([0, 0, Math.sin(ha), Math.cos(ha)],
                      [Math.sin(hb), 0, 0, Math.cos(hb)]),
                      [0, Math.sin(hg), 0, Math.cos(hg)]);
      var p = m.q; m.q = q;
      if (!p) return;

      // Turn since the last reading, expressed in the phone's own axes.
      var d = mul([-p[0], -p[1], -p[2], p[3]], q);
      if (d[3] < 0) { d[0] = -d[0]; d[1] = -d[1]; d[2] = -d[2]; }
      var rx = 2 * d[0], ry = 2 * d[1], rz = 2 * d[2];
      if (Math.abs(rx) + Math.abs(ry) + Math.abs(rz) > 1.0) return;   // sensor jump, ignore

      var s = toScreen(rx, ry);
      m.v[0] += s[0]; m.v[1] += s[1]; m.v[2] += rz;
      m.live = true;
    };

    var onMotion = function (e) {
      var a = e.acceleration;                     // gravity already removed
      if (!a || a.x === null || a.y === null || a.z === null) return;
      var now = performance.now();
      var dt = m.lastT ? (now - m.lastT) / 1000 : 0;
      m.lastT = now;
      if (dt <= 0 || dt > 0.1) { m.vel[0] = m.vel[1] = m.vel[2] = 0; return; }

      var sign = isIOS ? -1 : 1;                  // iOS reports acceleration with the opposite sign
      var acc = [a.x * sign, a.y * sign, a.z * sign];
      var keep = Math.exp(-dt / 0.3);             // speed fades quickly: no drift from noise
      for (var i = 0; i < 3; i++) {
        var ai = Math.abs(acc[i]) < 0.12 ? 0 : acc[i];   // ignore sensor hiss
        m.vel[i] = (m.vel[i] + ai * dt) * keep;
      }
      var s = toScreen(m.vel[0] * dt, m.vel[1] * dt);
      m.v[3] += s[0]; m.v[4] += s[1]; m.v[5] += m.vel[2] * dt;
    };

    var listen = function () {
      window.addEventListener('deviceorientation', onOrientation);
      window.addEventListener('devicemotion', onMotion);
    };

    if (!isIOS) { listen(); return; }
    if (!askOnIOS) return;            // no system dialog: the floating video just stays centred

    var ask = function () {
      document.removeEventListener('touchend', ask, true);
      document.removeEventListener('click', ask, true);
      var started = false;
      var ok = function (s) { if (s === 'granted' && !started) { started = true; listen(); } };
      try { DeviceMotionEvent.requestPermission().then(ok).catch(function () {}); } catch (err) {}
      try {
        if (typeof DeviceOrientationEvent !== 'undefined' &&
            typeof DeviceOrientationEvent.requestPermission === 'function') {
          DeviceOrientationEvent.requestPermission().then(ok).catch(function () {});
        }
      } catch (err2) {}
    };
    document.addEventListener('touchend', ask, true);
    document.addEventListener('click', ask, true);
  },

  // Returns what accumulated on one axis since the last call, and clears it.
  ARMotion_Take: function (axis) {
    var m = window.__arMotion;
    if (!m) return 0;
    var x = m.v[axis] || 0;
    m.v[axis] = 0;
    return x;
  },

  ARMotion_IsLive: function () {
    return (window.__arMotion && window.__arMotion.live) ? 1 : 0;
  },

  // ===========================================================================================
  //  Camera-image motion ("optical flow")
  //
  //  Works out how the phone moved by comparing small snapshots of the camera picture, which
  //  the viewer has already allowed. No extra permission on any phone.
  //
  //  Between two snapshots it finds how the picture content moved:
  //     value 0 = shift right      (fraction of the picture's height)
  //     value 1 = shift down       (fraction of the picture's height)
  //     value 2 = rotation         (radians, clockwise on screen)
  //     value 3 = zoom             (+ = content grew = phone moved closer)
  //  and adds that up until Unity reads it (ARFlow_Take).
  //
  //  Only runs while ARFlow_SetActive(1) - i.e. while the video is floating.
  // ===========================================================================================

  ARFlow_Init: function () {
    if (window.__arFlow) return;
    var f = window.__arFlow = {
      v: [0, 0, 0, 0], aspect: 0.75, timer: 0, prev: null, W: 0, H: 0,
      canvas: null, ctx: null, good: 0, bad: 0,
      on: false, gen: 0, lastTick: 0, watchdog: 0, useTimer: false
    };
    var SIZE = 64;            // snapshot height in pixels; small on purpose (speed, and it blurs noise)

    // Run once for every NEW camera frame. A fixed timer drifts against the camera's own
    // rhythm: some ticks see the same frame twice (no movement), the next sees two frames'
    // worth (double movement), and the video judders. requestVideoFrameCallback fires exactly
    // once per camera frame; a timer is only the fallback where that is missing or silent.
    f.schedule = function (gen) {
      if (!f.on || gen !== f.gen) return;
      var video = document.getElementById('webcam-video');
      var step = function () {
        if (!f.on || gen !== f.gen) return;
        var t0 = performance.now();
        f.lastTick = t0;
        // Never let this decorative effect cost the experience: an error is swallowed (the
        // loop carries on), and on a slow phone it measures every 2nd or 3rd camera frame.
        f.frame = (f.frame || 0) + 1;
        if (f.frame % (f.every || 1) === 0) {
          try { f.tick(); } catch (e) { f.prev = null; f.errors = (f.errors || 0) + 1; }
          var cost = performance.now() - t0;
          f.costMs = f.costMs ? f.costMs * 0.9 + cost * 0.1 : cost;
          f.every = f.costMs > 9 ? 3 : (f.costMs > 4.5 ? 2 : 1);
        }
        f.schedule(gen);
      };
      if (!f.useTimer && video && typeof video.requestVideoFrameCallback === 'function') {
        video.requestVideoFrameCallback(step);
      } else {
        f.timer = setTimeout(step, 33);
      }
    };

    // ---- small image helpers (images are Float32Array, row by row) ----
    var blur = function (s, w, h) {
      var o = new Float32Array(w * h), x, y;
      for (y = 0; y < h; y++) for (x = 0; x < w; x++) {
        var x0 = x > 0 ? x - 1 : x, x1 = x < w - 1 ? x + 1 : x;
        var y0 = y > 0 ? y - 1 : y, y1 = y < h - 1 ? y + 1 : y;
        o[y * w + x] = (s[y0 * w + x0] + s[y0 * w + x] + s[y0 * w + x1] +
                        s[y  * w + x0] + s[y  * w + x] + s[y  * w + x1] +
                        s[y1 * w + x0] + s[y1 * w + x] + s[y1 * w + x1]) / 9;
      }
      return o;
    };
    var half = function (s, w, h) {
      var W2 = w >> 1, H2 = h >> 1, o = new Float32Array(W2 * H2), x, y;
      for (y = 0; y < H2; y++) for (x = 0; x < W2; x++) {
        var i = (y * 2) * w + x * 2;
        o[y * W2 + x] = (s[i] + s[i + 1] + s[i + w] + s[i + w + 1]) * 0.25;
      }
      return o;
    };
    var sample = function (s, w, h, x, y) {       // bilinear; NaN when outside the picture
      if (!(x >= 0 && y >= 0 && x <= w - 1 && y <= h - 1)) return NaN;
      var xi = x | 0, yi = y | 0;
      if (xi >= w - 1) xi = w - 2;
      if (yi >= h - 1) yi = h - 2;
      var fx = x - xi, fy = y - yi, i = yi * w + xi;
      return (s[i] * (1 - fx) + s[i + 1] * fx) * (1 - fy) + (s[i + w] * (1 - fx) + s[i + w + 1] * fx) * fy;
    };
    var solve = function (A, b, n) {              // Gaussian elimination, partial pivoting
      var i, j, k;
      for (i = 0; i < n; i++) {
        var p = i;
        for (j = i + 1; j < n; j++) if (Math.abs(A[j][i]) > Math.abs(A[p][i])) p = j;
        if (Math.abs(A[p][i]) < 1e-9) return null;
        var tr = A[i]; A[i] = A[p]; A[p] = tr;
        var tb = b[i]; b[i] = b[p]; b[p] = tb;
        for (j = i + 1; j < n; j++) {
          var m = A[j][i] / A[i][i];
          for (k = i; k < n; k++) A[j][k] -= m * A[i][k];
          b[j] -= m * b[i];
        }
      }
      var x = new Array(n);
      for (i = n - 1; i >= 0; i--) {
        var sum = b[i];
        for (j = i + 1; j < n; j++) sum -= A[i][j] * x[j];
        x[i] = sum / A[i][i];
      }
      return x;
    };

    // Shift only, refined a few times. Finds (u, v) with  cur(x+u, y+v) ~ prev(x, y).
    var lkShift = function (I0, I1, w, h, u, v, iters) {
      for (var it = 0; it < iters; it++) {
        var a11 = 0, a12 = 0, a22 = 0, b1 = 0, b2 = 0, n = 0;
        for (var y = 1; y < h - 1; y++) for (var x = 1; x < w - 1; x++) {
          var J = sample(I1, w, h, x + u, y + v);
          if (J !== J) continue;
          var i = y * w + x;
          var gx = (I0[i + 1] - I0[i - 1]) * 0.5, gy = (I0[i + w] - I0[i - w]) * 0.5, r = J - I0[i];
          a11 += gx * gx; a12 += gx * gy; a22 += gy * gy; b1 += gx * r; b2 += gy * r; n++;
        }
        var det = a11 * a22 - a12 * a12;
        if (n < 20 || det < 1e-3 * n * n) return null;      // nothing to hold on to
        u -= (a22 * b1 - a12 * b2) / det;
        v -= (a11 * b2 - a12 * b1) / det;
      }
      return [u, v];
    };

    // Shift + rotation + zoom about the picture centre.
    //   u = a - rot*yc + zoom*xc      v = b + rot*xc + zoom*yc
    var lkSimilarity = function (I0, I1, w, h, p, iters) {
      var cx = (w - 1) * 0.5, cy = (h - 1) * 0.5;
      for (var it = 0; it < iters; it++) {
        var A = [[0, 0, 0, 0], [0, 0, 0, 0], [0, 0, 0, 0], [0, 0, 0, 0]], b = [0, 0, 0, 0], n = 0;
        for (var y = 1; y < h - 1; y++) for (var x = 1; x < w - 1; x++) {
          var xc = x - cx, yc = y - cy;
          var J = sample(I1, w, h, x + p[0] - p[2] * yc + p[3] * xc, y + p[1] + p[2] * xc + p[3] * yc);
          if (J !== J) continue;
          var i = y * w + x;
          var gx = (I0[i + 1] - I0[i - 1]) * 0.5, gy = (I0[i + w] - I0[i - w]) * 0.5, r = J - I0[i];
          var j0 = gx, j1 = gy, j2 = gy * xc - gx * yc, j3 = gx * xc + gy * yc;
          var jj = [j0, j1, j2, j3];
          for (var q = 0; q < 4; q++) {
            b[q] -= jj[q] * r;
            for (var s = q; s < 4; s++) A[q][s] += jj[q] * jj[s];
          }
          n++;
        }
        if (n < 40) return null;
        for (var q2 = 1; q2 < 4; q2++) for (var s2 = 0; s2 < q2; s2++) A[q2][s2] = A[s2][q2];
        var d = solve(A, b, 4);
        if (!d) return null;
        p = [p[0] + d[0], p[1] + d[1], p[2] + d[2], p[3] + d[3]];
      }
      return p;
    };

    var meanDiff = function (I0, I1, w, h, p) {   // how well the pictures agree under motion p
      var cx = (w - 1) * 0.5, cy = (h - 1) * 0.5, sum = 0, n = 0;
      for (var y = 2; y < h - 2; y += 2) for (var x = 2; x < w - 2; x += 2) {
        var xc = x - cx, yc = y - cy;
        var J = sample(I1, w, h, x + p[0] - p[2] * yc + p[3] * xc, y + p[1] + p[2] * xc + p[3] * yc);
        if (J !== J) continue;
        sum += Math.abs(J - I0[y * w + x]); n++;
      }
      return n > 10 ? sum / n : 1e9;
    };

    var pyramid = function (img, w, h) {
      var l0 = blur(img, w, h), l1 = half(l0, w, h), l2 = half(l1, w >> 1, h >> 1);
      return [l0, l1, l2];
    };

    // prev, cur: pyramids of two snapshots, size w x h. Returns [right, down, rot, zoom] in
    // pixels / radians / ratio, or null when the pictures give nothing reliable.
    f.estimate = function (P, C, w, h) {
      var w1 = w >> 1, h1 = h >> 1, w2 = w1 >> 1, h2 = h1 >> 1;
      var u = 0, v = 0, t;

      // A plain wall, a dark room or a covered lens has no detail to follow. Any answer from
      // it would be made of sensor noise, so give none.
      var I = P[0], detail = 0, cnt = 0;
      for (var yy = 1; yy < h - 1; yy += 2) for (var xx = 1; xx < w - 1; xx += 2) {
        var k = yy * w + xx, ex = I[k + 1] - I[k - 1], ey = I[k + w] - I[k - w];
        detail += ex * ex + ey * ey; cnt++;
      }
      if (detail / cnt < 12) return null;
      t = lkShift(P[2], C[2], w2, h2, 0, 0, 4);                // coarse: catches big moves
      if (t) { u = t[0] * 2; v = t[1] * 2; }
      t = lkShift(P[1], C[1], w1, h1, u, v, 3);
      if (t) { u = t[0] * 2; v = t[1] * 2; } else { u *= 2; v *= 2; }
      var p = lkSimilarity(P[0], C[0], w, h, [u, v, 0, 0], 3);  // fine: adds rotation and zoom
      if (!p) return null;

      // Sanity: the answer must explain the change clearly better than "nothing moved",
      // and must be a plausible hand movement.
      var still = meanDiff(P[0], C[0], w, h, [0, 0, 0, 0]);
      var moved = meanDiff(P[0], C[0], w, h, p);
      if (!(moved < still * 0.85))
      {
        // Not clearly better than "nothing moved": believe it only if it is itself a tiny move.
        if (Math.abs(p[0]) + Math.abs(p[1]) > 0.6 || Math.abs(p[2]) > 0.01 || Math.abs(p[3]) > 0.01) return null;
      }
      if (Math.abs(p[0]) > w * 0.45 || Math.abs(p[1]) > h * 0.45 ||
          Math.abs(p[2]) > 0.35 || Math.abs(p[3]) > 0.3) return null;
      return p;
    };
    f.pyramid = pyramid;

    f.tick = function () {
      var video = document.getElementById('webcam-video');
      if (!video || video.readyState < 2 || !video.videoWidth || !video.videoHeight) return;

      var asp = video.videoWidth / video.videoHeight;
      var H = SIZE, W = Math.max(16, Math.round(SIZE * asp / 4) * 4);
      if (!f.canvas || f.W !== W || f.H !== H) {
        f.canvas = document.createElement('canvas');
        f.canvas.width = W; f.canvas.height = H;
        f.ctx = f.canvas.getContext('2d', { willReadFrequently: true });
        f.W = W; f.H = H; f.prev = null;
      }
      f.aspect = asp;

      var px;
      try {
        f.ctx.drawImage(video, 0, 0, W, H);
        px = f.ctx.getImageData(0, 0, W, H).data;
      } catch (e) { return; }

      var g = new Float32Array(W * H);
      for (var i = 0, j = 0; i < g.length; i++, j += 4) g[i] = (px[j] + 2 * px[j + 1] + px[j + 2]) * 0.25;
      var cur = pyramid(g, W, H);

      var prev = f.prev; f.prev = cur;
      if (!prev) return;

      var p = f.estimate(prev, cur, W, H);
      if (!p) { f.bad++; return; }
      f.good++;

      // Hand held "still" is never perfectly still, and the sensor adds grain. Movements
      // smaller than that are dropped so the floating video does not tremble.
      if (Math.abs(p[0]) + Math.abs(p[1]) < 0.05) { p[0] = 0; p[1] = 0; }
      if (Math.abs(p[2]) < 0.0012) p[2] = 0;
      if (Math.abs(p[3]) < 0.0012) p[3] = 0;

      f.v[0] += p[0] / H; f.v[1] += p[1] / H; f.v[2] += p[2]; f.v[3] += p[3];
    };
  },

  ARFlow_SetActive: function (on) {
    var f = window.__arFlow;
    if (!f) return;
    if (on) {
      if (f.on) return;
      f.on = true; f.gen++; f.prev = null; f.v = [0, 0, 0, 0];
      f.lastTick = performance.now();
      f.schedule(f.gen);
      // If the per-frame callback never fires on this browser, switch to the timer.
      f.watchdog = setInterval(function () {
        if (f.on && !f.useTimer && performance.now() - f.lastTick > 600) {
          f.useTimer = true; f.gen++; f.prev = null; f.schedule(f.gen);
        }
      }, 300);
    } else {
      if (!f.on) return;
      f.on = false; f.gen++; f.prev = null;
      if (f.timer) { clearTimeout(f.timer); f.timer = 0; }
      if (f.watchdog) { clearInterval(f.watchdog); f.watchdog = 0; }
    }
  },

  // Returns what accumulated on one value since the last call, and clears it.
  ARFlow_Take: function (index) {
    var f = window.__arFlow;
    if (!f) return 0;
    var x = f.v[index] || 0;
    f.v[index] = 0;
    return x;
  },

  // Width / height of the camera picture the shifts are measured in.
  ARFlow_Aspect: function () {
    return window.__arFlow ? window.__arFlow.aspect : 0.75;
  }
});
