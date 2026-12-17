// Phone-motion feed for ARDetachedVideoView (the floating "keep watching" video).
//
// Accumulates how far the phone has turned (radians, in screen axes) between reads, from the
// browser's devicemotion sensor. Unity reads and clears it once per frame.
//
//   axis 0 = about the screen's right axis  (phone tips up / down)
//   axis 1 = about the screen's up axis     (phone turns left / right)
//   axis 2 = about the axis out of the screen (phone rolls)
//
// Android needs no permission. iOS only delivers motion after the user allows it, and the
// request must come from a tap, so on iOS it is asked on the first tap after ARMotion_Start.
mergeInto(LibraryManager.library, {

  ARMotion_Start: function () {
    if (window.__arMotion) return;
    var m = window.__arMotion = { v: [0, 0, 0], last: 0, live: false };
    var D2R = Math.PI / 180;

    var onMotion = function (e) {
      var r = e.rotationRate;
      if (!r || r.alpha === null || r.beta === null || r.gamma === null) return;

      var now = performance.now();
      var dt = m.last ? (now - m.last) / 1000 : 0;
      m.last = now;
      if (dt <= 0 || dt > 0.1) return;          // first sample, or the tab was asleep
      m.live = true;

      var dx = r.beta  * D2R * dt;              // about device x (right)
      var dy = r.gamma * D2R * dt;              // about device y (top of phone)
      var dz = r.alpha * D2R * dt;              // about device z (out of the screen)

      // Device axes -> screen axes, for when the page is shown in landscape.
      var a = (screen.orientation && typeof screen.orientation.angle === 'number')
                ? screen.orientation.angle : (window.orientation || 0);
      a = ((a % 360) + 360) % 360;
      var sx = dx, sy = dy;
      if (a === 90)       { sx = -dy; sy =  dx; }
      else if (a === 180) { sx = -dx; sy = -dy; }
      else if (a === 270) { sx =  dy; sy = -dx; }

      m.v[0] += sx; m.v[1] += sy; m.v[2] += dz;
    };

    var listen = function () { window.addEventListener('devicemotion', onMotion); };

    var needsAsk = typeof DeviceMotionEvent !== 'undefined' &&
                   typeof DeviceMotionEvent.requestPermission === 'function';
    if (!needsAsk) { listen(); return; }

    var ask = function () {
      document.removeEventListener('touchend', ask, true);
      document.removeEventListener('click', ask, true);
      try {
        DeviceMotionEvent.requestPermission()
          .then(function (s) { if (s === 'granted') listen(); })
          .catch(function () {});
      } catch (err) {}
    };
    document.addEventListener('touchend', ask, true);
    document.addEventListener('click', ask, true);
  },

  // Returns the turn accumulated on one axis since the last call, and clears it.
  ARMotion_Take: function (axis) {
    var m = window.__arMotion;
    if (!m) return 0;
    var x = m.v[axis] || 0;
    m.v[axis] = 0;
    return x;
  },

  ARMotion_IsLive: function () {
    return (window.__arMotion && window.__arMotion.live) ? 1 : 0;
  }
});
