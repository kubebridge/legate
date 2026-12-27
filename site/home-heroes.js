// SPDX-License-Identifier: Apache-2.0
// Two alternative hero drawings, both computed per pixel so a million sessions cost no geometry.
// LegateHeroes.box: one box of 1,000,000 cells that opens where you point.
// LegateHeroes.timeline: one line per session, scrolling through time and restarts.
(function () {
  'use strict';

  const tools = window.LegateField.tools;

  // The same integer hash in GLSL and JavaScript, so a hovered session reads the state it shows.
  const HASH = `
  uint scramble(uint h) { h ^= h >> 16; h *= 0x7feb352du; h ^= h >> 15; h *= 0x846ca68bu; h ^= h >> 16; return h; }
  float chance(int a, int b) { return float(scramble(uint(a) * 0x9e3779b1u ^ scramble(uint(b) + 0x632be5abu)) >> 8) / 16777216.0; }`;
  function scramble(h) {
    h ^= h >>> 16; h = Math.imul(h, 0x7feb352d);
    h ^= h >>> 15; h = Math.imul(h, 0x846ca68b);
    h ^= h >>> 16; return h >>> 0;
  }
  function chance(a, b) {
    return (scramble(Math.imul(a, 0x9e3779b1) ^ scramble((b + 0x632be5ab) | 0)) >>> 8) / 16777216;
  }
  const clamp = function (value, low, high) { return Math.max(low, Math.min(high, value)); };
  const ease = function (p) { p = clamp(p, 0, 1); return p * p * (3 - 2 * p); };

  function painter(canvas, vertex, fragment, names) {
    const gl = canvas.getContext('webgl2', { alpha: true, antialias: true });
    if (!gl) return null;
    const program = gl.createProgram();
    [[gl.VERTEX_SHADER, vertex], [gl.FRAGMENT_SHADER, fragment]].forEach(function (part) {
      const shader = gl.createShader(part[0]);
      gl.shaderSource(shader, part[1]);
      gl.compileShader(shader);
      if (!gl.getShaderParameter(shader, gl.COMPILE_STATUS)) console.warn('Legate hero:', gl.getShaderInfoLog(shader));
      gl.attachShader(program, shader);
    });
    gl.linkProgram(program);
    if (!gl.getProgramParameter(program, gl.LINK_STATUS)) return null;
    gl.useProgram(program);
    gl.clearColor(0, 0, 0, 0);
    const at = {};
    names.forEach(function (name) { at[name] = gl.getUniformLocation(program, 'u_' + name); });
    return {
      gl: gl, at: at,
      colors: function (list) {
        const style = getComputedStyle(document.documentElement);
        list.forEach(function (name) { gl.uniform3fv(at[name], tools.hex(style.getPropertyValue('--field-' + name))); });
      },
      size: function (width, height) {
        const ratio = Math.min(window.devicePixelRatio || 1, 2);
        canvas.width = Math.round(width * ratio);
        canvas.height = Math.round(height * ratio);
        gl.viewport(0, 0, canvas.width, canvas.height);
        return ratio;
      }
    };
  }

  // Shared start, resize, theme and teardown handling.
  function run(canvas, options, arrange, draw, colors) {
    let drawing = false;
    const paint = function (time) {
      drawing = true;
      draw(time);
      if (options.onFrame) options.onFrame();
      drawing = false;
    };
    colors();
    arrange();
    const runner = tools.loop(canvas, paint);
    if (options.still) runner.pause(true);
    paint(0);
    const resize = new ResizeObserver(function () { arrange(); runner.redraw(); });
    resize.observe(canvas);
    const unwatch = tools.onThemeChange(function () { colors(); runner.redraw(); });
    return {
      pause: runner.pause,
      refresh: function () { if (!drawing) runner.redraw(); },
      destroy: function () { runner.stop(); resize.disconnect(); unwatch(); tools.release(canvas); }
    };
  }

  /* The box */
  const SIDE = 100, OPEN = 74, SPREAD = 1.25, YAW = Math.PI / 4, TILT = 0.5;

  const BOX_VERTEX = `#version 300 es
  precision highp float;
  layout(location=0) in vec4 a_corner;   // back from the front corner along x and z, down, face
  uniform vec3 u_extent;                 // cells along x, slabs, cells along z
  uniform vec4 u_place;                  // scale x, scale y, center x, center y
  uniform float u_open, u_focus, u_yaw, u_tilt;
  out vec3 v_at;
  flat out int v_face, v_slab;
  flat out float v_gap;
  float drop(float slab) { return slab + u_open / (1.0 + exp(-(slab - 0.5 - u_focus) / ${SPREAD})); }
  void main() {
    float slab = float(gl_InstanceID);
    float top = drop(slab);
    v_gap = gl_InstanceID == 0 ? 1000.0 : top - drop(slab - 1.0) - 1.0;
    v_at = vec3(a_corner.x * u_extent.x, a_corner.y * u_extent.z, a_corner.z);
    v_face = int(a_corner.w);
    v_slab = gl_InstanceID;
    vec3 p = vec3(u_extent.x * 0.5 - v_at.x, (u_extent.y + u_open) * 0.5 - top - a_corner.z * 0.86, u_extent.z * 0.5 - v_at.y);
    float across = p.x * cos(u_yaw) - p.z * sin(u_yaw), toward = p.x * sin(u_yaw) + p.z * cos(u_yaw);
    vec2 screen = vec2(across, p.y * cos(u_tilt) - toward * sin(u_tilt));
    gl_Position = vec4(screen * u_place.xy + u_place.zw, -(toward * cos(u_tilt) + p.y * sin(u_tilt)) / 400.0, 1.0);
  }`;

  const BOX_FRAGMENT = `#version 300 es
  precision highp float;
  precision highp int;
  in vec3 v_at;
  flat in int v_face, v_slab;
  flat in float v_gap;
  uniform vec3 u_extent, u_idle, u_work, u_wait, u_pick, u_ground;
  uniform float u_time;
  uniform int u_picked;
  out vec4 color;
  ${HASH}
  float heat(vec3 c) {
    float drift = sin(c.x * 0.083 + u_time * 0.06 + 1.7 * sin(c.y * 0.11)) * sin(c.z * 0.071 - u_time * 0.05 + 1.3 * sin(c.x * 0.05 + c.y * 0.06));
    return 0.018 + 0.34 * pow(max(drift, 0.0), 1.6);
  }
  void main() {
    vec2 at = v_face == 0 ? v_at.xy : v_face == 1 ? vec2(v_at.y, v_at.z) : vec2(v_at.x, v_at.z);
    ivec2 back = ivec2(clamp(floor(v_at.xy), vec2(0.0), max(vec2(0.0), ceil(u_extent.xz) - 1.0)));
    if (v_face == 1) back.x = 0;
    if (v_face == 2) back.y = 0;
    int cell = back.x + back.y * ${SIDE} + v_slab * ${SIDE * SIDE};

    float period = 5.0 + 9.0 * chance(cell, 1), turn = u_time / period + chance(cell, 2);
    float roll = chance(cell, int(floor(turn)) + 10), along = fract(turn);
    float level = smoothstep(0.0, 0.07, along) * smoothstep(1.0, 0.93, along);
    float limit = heat(vec3(float(back.x), float(v_slab), float(back.y)));
    level *= smoothstep(0.0, 0.01, limit - roll);
    float waiting = step(roll, limit * 0.11);
    if (cell == 0) { level = 1.0; waiting = 0.0; }

    vec2 width = fwidth(at), inside = min(fract(at), 1.0 - fract(at));
    vec2 cover = smoothstep(0.1 - width * 0.6, 0.1 + width * 0.6, inside);
    cover = mix(cover, vec2(0.8), smoothstep(0.45, 1.0, width));
    float mask = cover.x * (v_face == 0 ? cover.y : 1.0);

    float light = v_face == 0 ? 1.0 : v_face == 1 ? 0.28 : 0.66;
    float shade = 1.0;
    if (v_face == 0 && v_slab > 0) {
      float depth = min(v_at.x, v_at.y);
      shade = mix(0.12, 1.0, exp(-depth / (max(v_gap, 0.0) * 1.9 + 0.4)));
    }
    vec3 body = mix(u_ground, u_idle, 0.12 + 0.3 * light);
    vec3 idle = mix(u_ground, u_idle, 0.32 + 0.68 * light);
    vec3 busy = mix(u_work, u_wait, waiting) * (0.78 + 0.22 * light);
    vec3 tone = mix(idle, busy, level);
    if (cell == u_picked) tone = u_pick;
    vec3 paint = mix(body, tone, mask);
    color = vec4(mix(mix(u_ground, u_idle, 0.16), paint, mix(shade, 1.0, level * 0.6)), 1.0);
  }`;

  function box(canvas, options) {
    const paint = painter(canvas, BOX_VERTEX, BOX_FRAGMENT,
      ['extent', 'place', 'open', 'focus', 'yaw', 'tilt', 'time', 'picked', 'idle', 'work', 'wait', 'pick', 'ground']);
    if (!paint) return null;
    const gl = paint.gl, at = paint.at;
    gl.enable(gl.DEPTH_TEST);
    const corners = [];
    const face = function (a, b, c, d, id) { [a, b, c, b, d, c].forEach(function (v) { corners.push(v[0], v[1], v[2], id); }); };
    face([0, 0, 0], [1, 0, 0], [0, 1, 0], [1, 1, 0], 0);
    face([0, 0, 0], [0, 1, 0], [0, 0, 1], [0, 1, 1], 1);
    face([0, 0, 0], [1, 0, 0], [0, 0, 1], [1, 0, 1], 2);
    gl.bindBuffer(gl.ARRAY_BUFFER, gl.createBuffer());
    gl.bufferData(gl.ARRAY_BUFFER, new Float32Array(corners), gl.STATIC_DRAW);
    gl.enableVertexAttribArray(0);
    gl.vertexAttribPointer(0, 4, gl.FLOAT, false, 0, 0);
    gl.uniform1f(at.tilt, TILT);

    let width = 1, height = 1, area = null, view = null, pointer = null, picked = -1, now = 0, last = 0, focus = 18;

    function arrange() {
      const bounds = canvas.getBoundingClientRect();
      if (!bounds.width || !bounds.height) return;
      width = bounds.width; height = bounds.height;
      area = options.area();
      paint.size(width, height);
    }

    // One cell, then a row, then a sheet, then the whole box, then it opens.
    function stage(time) {
      if (options.still) return { x: SIDE, y: SIDE, z: SIDE, open: 1 };
      const grow = function (start, length) { return Math.pow(SIDE, ease((time - start) / length)); };
      return { x: grow(0.7, 0.9), z: grow(1.5, 0.9), y: grow(2.3, 1.1), open: ease((time - 3.4) / 1.3) };
    }

    function draw(time) {
      const size = stage(time), yaw = YAW + (options.still ? 0 : Math.sin(time * 0.19) * 0.1);
      now = options.still ? 40 : time + 40;
      const open = OPEN * size.open;
      const drift = options.still ? 26 : 50 - 33 * Math.cos(time * 0.24 - 1.05);
      const target = pointer ? clamp((pointer.y - view.top) / (view.bottom - view.top) * (SIDE + OPEN) - OPEN / 2, 3, 97) : drift;
      focus += (target - focus) * (options.still ? 1 : 1 - Math.exp(-(time - last) * 4.5));
      last = time;
      const flat = (size.x + size.z) * Math.SQRT1_2;
      const wide = flat * 1.03, tall = (size.y + open) * Math.cos(TILT) + flat * Math.sin(TILT);
      const unit = Math.min(area.width / wide, area.height / tall, 190);
      const cx = area.x + area.width / 2, cy = area.y + area.height / 2;
      view = { unit: unit, yaw: yaw, open: open, size: size, cx: cx, cy: cy, top: cy - tall * unit / 2, bottom: cy + tall * unit / 2 };
      gl.uniform3f(at.extent, size.x, size.y, size.z);
      gl.uniform4f(at.place, 2 * unit / width, 2 * unit / height, 2 * cx / width - 1, 1 - 2 * cy / height);
      gl.uniform1f(at.open, open);
      gl.uniform1f(at.focus, focus);
      gl.uniform1f(at.yaw, yaw);
      gl.uniform1f(at.time, now);
      gl.uniform1i(at.picked, picked);
      gl.clear(gl.COLOR_BUFFER_BIT | gl.DEPTH_BUFFER_BIT);
      gl.drawArraysInstanced(gl.TRIANGLES, 0, 18, Math.ceil(size.y - 0.001));
      if (options.onCount) options.onCount(Math.round(size.x) * Math.round(size.y) * Math.round(size.z));
    }

    function status(cell) {
      if (cell === 0) return 'working';
      const turn = now / (5 + 9 * chance(cell, 1)) + chance(cell, 2), roll = chance(cell, Math.floor(turn) + 10);
      const x = cell % SIDE, z = Math.floor(cell / SIDE) % SIDE, y = Math.floor(cell / SIDE / SIDE);
      const drift = Math.sin(x * 0.083 + now * 0.06 + 1.7 * Math.sin(y * 0.11)) * Math.sin(z * 0.071 - now * 0.05 + 1.3 * Math.sin(x * 0.05 + y * 0.06));
      const limit = 0.018 + 0.34 * Math.pow(Math.max(drift, 0), 1.6);
      return roll < limit * 0.11 ? 'waiting' : roll < limit ? 'working' : 'idle';
    }

    // Casts the pointer onto each slab's three visible faces and keeps the nearest hit.
    function hit(px, py) {
      const half = SIDE / 2, sx = (px - view.cx) / view.unit, sy = -(py - view.cy) / view.unit;
      const c = Math.cos(view.yaw), s = Math.sin(view.yaw), ct = Math.cos(TILT), st = Math.sin(TILT);
      const drop = function (i) { return i + view.open / (1 + Math.exp(-(i - 0.5 - focus) / SPREAD)); };
      let best = -Infinity, cell = -1;
      const consider = function (x, y, z, slab) {
        const bx = half - x, bz = half - z;
        if (bx < -0.01 || bz < -0.01 || bx >= SIDE || bz >= SIDE) return;
        const near = (x * s + z * c) * ct + y * st;
        if (near <= best) return;
        best = near;
        cell = Math.max(0, Math.floor(bx)) + Math.max(0, Math.floor(bz)) * SIDE + slab * SIDE * SIDE;
      };
      for (let i = 0; i < SIDE; i++) {
        const top = (SIDE + view.open) / 2 - drop(i), toward = (top * ct - sy) / st;
        consider(sx * c + toward * s, top, toward * c - sx * s, i);
        // Side faces: x or z is fixed at the front, so solve for the other axis and the height.
        const zx = (half * c - sx) / s, yx = (sy + (half * s + zx * c) * st) / ct;
        if (yx <= top && yx >= top - 0.86) consider(half, yx, zx, i);
        const xz = (sx + half * s) / c, yz = (sy + (xz * s + half * c) * st) / ct;
        if (yz <= top && yz >= top - 0.86) consider(xz, yz, half, i);
      }
      return cell;
    }

    const runner = run(canvas, options, arrange, draw, function () { paint.colors(['idle', 'work', 'wait', 'pick', 'ground']); });
    return {
      pause: runner.pause, destroy: runner.destroy,
      pick: function (px, py) {
        const reach = view.size.x * view.unit * 0.8;
        const over = px >= 0 && view.size.open > 0.5 && Math.abs(px - view.cx) < reach && py > view.top - 20 && py < view.bottom + 20;
        pointer = over ? { x: px, y: py } : null;
        const cell = over ? hit(px, py) : -1;
        if (cell !== picked || over) { picked = cell; runner.refresh(); }
        return cell < 0 ? null : { index: cell, x: px, y: py - 6, status: status(cell) };
      }
    };
  }

  /* The timeline */
  const PITCH = 4, SPEED = 46, RESTART = 25, GAP = 1, LENS = 120, ZOOM = 7;

  const LINE_VERTEX = `#version 300 es
  const vec2 corners[3] = vec2[3](vec2(-1.0, -1.0), vec2(3.0, -1.0), vec2(-1.0, 3.0));
  void main() { gl_Position = vec4(corners[gl_VertexID], 0.0, 1.0); }`;

  const LINE_FRAGMENT = `#version 300 es
  precision highp float;
  precision highp int;
  uniform vec4 u_view;                   // width, height, top of the lines, pixel ratio
  uniform vec3 u_lens;                   // center y, strength, spread of the opening
  uniform vec3 u_idle, u_work, u_wait, u_back, u_pick;
  uniform float u_now;
  uniform int u_picked;
  out vec4 color;
  ${HASH}
  void main() {
    float x = gl_FragCoord.x / u_view.w, y = u_view.y - gl_FragCoord.y / u_view.w;
    if (y < u_view.z) { color = vec4(0.0); return; }

    // A lens spreads the lines apart around the pointer.
    float s = y - u_lens.x, q = s / ${LENS}.0, slope = 1.0;
    if (abs(q) < 1.0) {
      float low = 1.0 / (1.0 + ${ZOOM - 1}.0 * u_lens.y);
      s = ${LENS}.0 * q * (low + (1.0 - low) * q * q);
      slope = low + 3.0 * (1.0 - low) * q * q;
    }
    float line = (u_lens.x + s - u_view.z) / ${PITCH}.0;
    int row = int(floor(line));
    float v = fract(line) - 0.5, thick = ${PITCH}.0 / slope, middle = floor((u_view.y - u_view.z) / ${PITCH * 2}.0);
    float shown = clamp(u_lens.z - abs(float(row) - middle), 0.0, 1.0);

    float t = u_now - (u_view.x - x) / ${SPEED}.0;
    float since = mod(t, ${RESTART}.0);
    if (since < ${GAP}.0) { color = vec4(0.0); return; }

    float period = 5.0 + 8.0 * chance(row, 1), shift = period * chance(row, 2);
    float turn = floor((t + shift) / period), into = (t + shift) - turn * period, began = turn * period - shift;
    float crowd = 0.5 + 0.5 * sin(float(row) * 0.047 + began * 0.23 + 2.4 * sin(float(row) * 0.017 - began * 0.06));
    int n = int(turn);
    float from = period * (0.02 + 0.24 * chance(row, n + 501)), to = from + period * (0.24 + 0.46 * chance(row, n + 907));
    // Most turns that meet a restart are busy ones, so the recovery is easy to see.
    float restart = floor((began + to) / ${RESTART}.0) * ${RESTART}.0;
    float likely = began + from < restart ? 0.7 : 0.14 + 0.82 * crowd * crowd;
    float busy = step(chance(row, n + 10), likely);
    float asks = step(chance(row, n + 1301), 0.17);
    float holdFrom = mix(from, to, 0.35), holdTo = mix(from, to, 0.72);

    float resumed = step(began + from, t - since);

    float tail = 0.35 * thick * (1.0 - abs(v) / 0.35);
    float a = (into - from) * ${SPEED}.0, b = (to - into) * ${SPEED}.0 - max(tail, 0.0);
    float along = clamp(a + 0.5, 0.0, 1.0) * clamp(b + 0.5, 0.0, 1.0) * busy;
    float bar = clamp((0.35 - abs(v)) * thick + 0.5, 0.0, 1.0) * along;
    float rule = clamp((0.5 / thick - abs(v)) * thick + 0.5, 0.0, 1.0) * 0.55;
    float held = asks * step(holdFrom, into) * step(into, holdTo);

    vec3 dye = mix(mix(u_work, u_back, resumed), u_wait, held);
    float cover = max(bar, rule);
    vec3 base = row == u_picked ? u_pick : u_idle;
    if (row == u_picked) cover = max(cover, rule / 0.55);
    vec3 tone = mix(base, dye, clamp(bar / max(cover, 0.001), 0.0, 1.0));
    cover *= shown * smoothstep(0.0, 56.0, y - u_view.z);
    color = vec4(tone * cover, cover);
  }`;

  function timeline(canvas, options) {
    const paint = painter(canvas, LINE_VERTEX, LINE_FRAGMENT, ['view', 'lens', 'now', 'picked', 'idle', 'work', 'wait', 'back', 'pick']);
    if (!paint) return null;
    const gl = paint.gl, at = paint.at;
    gl.bindVertexArray(gl.createVertexArray());
    let width = 1, height = 1, top = 0, now = 0, last = 0, pointer = null, lensY = 0, strength = 0, ratio = 1, picked = -1;

    function arrange() {
      const bounds = canvas.getBoundingClientRect();
      if (!bounds.width || !bounds.height) return;
      width = bounds.width; height = bounds.height;
      top = options.top();
      ratio = paint.size(width, height);
      if (!pointer) lensY = top + (height - top) / 2;
    }

    // Starts on one enlarged line, then the rest arrive from the middle outwards.
    function draw(time) {
      const intro = options.still ? 1 : ease((time - 0.8) / 1.8), step = 1 - Math.exp(-(time - last) * 12);
      last = time;
      now = (options.still ? 0 : time) + 64;
      if (pointer) lensY = strength < 0.05 ? pointer.y : lensY + (pointer.y - lensY) * (options.still ? 1 : step);
      const wanted = pointer ? 1 : 0;
      strength = options.still ? wanted : strength + (wanted - strength) * step * 0.6;
      const rows = (height - top) / PITCH;
      gl.uniform4f(at.view, width, height, top, ratio);
      gl.uniform3f(at.lens, lensY, Math.max(strength, 1 - ease((time - 1.1) / 1.5) * 1 - (options.still ? 1 : 0)), 0.9 + Math.pow(intro, 2.2) * rows);
      gl.uniform1f(at.now, now);
      gl.uniform1i(at.picked, picked);
      gl.clear(gl.COLOR_BUFFER_BIT);
      gl.drawArrays(gl.TRIANGLES, 0, 3);
      if (options.onRestarts) {
        const marks = [];
        for (let n = Math.floor(now / RESTART); n * RESTART > now - width / SPEED - GAP; n--) {
          marks.push({ x: width - (now - n * RESTART) * SPEED, width: GAP * SPEED });
        }
        options.onRestarts(intro > 0.9 ? marks : [], top);
      }
    }

    function status(row, x) {
      const t = now - (width - x) / SPEED;
      if (((t % RESTART) + RESTART) % RESTART < GAP) return 'down';
      const period = 5 + 8 * chance(row, 1), shift = period * chance(row, 2);
      const n = Math.floor((t + shift) / period), into = t + shift - n * period, began = n * period - shift;
      const crowd = 0.5 + 0.5 * Math.sin(row * 0.047 + began * 0.23 + 2.4 * Math.sin(row * 0.017 - began * 0.06));
      const from = period * (0.02 + 0.24 * chance(row, n + 501)), length = period * (0.24 + 0.46 * chance(row, n + 907));
      const restart = Math.floor((began + from + length) / RESTART) * RESTART;
      if (chance(row, n + 10) > (began + from < restart ? 0.7 : 0.14 + 0.82 * crowd * crowd)) return 'idle';
      if (into < from || into > from + length) return 'idle';
      const part = (into - from) / length;
      return chance(row, n + 1301) <= 0.17 && part >= 0.35 && part <= 0.72 ? 'waiting' : began + from <= t - (t % RESTART) ? 'back' : 'working';
    }

    const runner = run(canvas, options, arrange, draw, function () { paint.colors(['idle', 'work', 'wait', 'back', 'pick']); });
    return {
      pause: runner.pause, destroy: runner.destroy,
      pick: function (px, py) {
        pointer = px >= 0 && py > top + 8 && last > (options.still ? -1 : 2.6) ? { x: px, y: py } : null;
        if (!pointer) { picked = -1; runner.refresh(); return null; }
        let s = py - lensY;
        const q = s / LENS, low = 1 / (1 + (ZOOM - 1) * strength);
        if (Math.abs(q) < 1) s = LENS * q * (low + (1 - low) * q * q);
        const row = picked = Math.floor((lensY + s - top) / PITCH);
        runner.refresh();
        return { index: row, x: px, y: py - 20, status: status(row, px) };
      }
    };
  }

  window.LegateHeroes = { box: box, timeline: timeline };
})();
