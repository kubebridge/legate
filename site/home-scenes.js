// SPDX-License-Identifier: Apache-2.0
// The landing page's two WebGL 2 drawings.
// LegateScenes.box: one agent that grows into one closed box, which opens where you point. It draws 100,000
// cells and counts to 1,000,000: a million would each be too small to see as a block.
// LegateScenes.flag: one large Legate standard.
(function () {
  'use strict';

  const touch = window.matchMedia('(pointer: coarse)').matches;
  const clamp = function (value, low, high) { return Math.max(low, Math.min(high, value)); };
  const ease = function (p) { p = clamp(p, 0, 1); return p * p * (3 - 2 * p); };

  // Compiles a program and keeps it alive across a lost context, which phones cause when switching apps.
  function painter(canvas, vertex, fragment, setup) {
    const gl = canvas.getContext('webgl2', { alpha: true, antialias: true });
    if (!gl) return null;
    const self = { gl: gl, at: null, build: null, restored: null };
    self.build = function () {
      const program = gl.createProgram();
      [[gl.VERTEX_SHADER, vertex], [gl.FRAGMENT_SHADER, fragment]].forEach(function (part) {
        const shader = gl.createShader(part[0]);
        gl.shaderSource(shader, part[1]);
        gl.compileShader(shader);
        gl.attachShader(program, shader);
      });
      gl.linkProgram(program);
      if (!gl.getProgramParameter(program, gl.LINK_STATUS)) return false;
      gl.useProgram(program);
      gl.clearColor(0, 0, 0, 0);
      gl.enable(gl.DEPTH_TEST);
      gl.depthFunc(gl.LEQUAL);
      self.at = {};
      const total = gl.getProgramParameter(program, gl.ACTIVE_UNIFORMS);
      for (let i = 0; i < total; i++) {
        const name = gl.getActiveUniform(program, i).name;
        self.at[name.slice(2)] = gl.getUniformLocation(program, name);
      }
      setup(gl, self.at);
      return true;
    };
    self.colors = function (list) {
      const style = getComputedStyle(document.documentElement);
      Object.keys(list).forEach(function (name) {
        const n = parseInt(style.getPropertyValue(list[name]).trim().slice(1), 16);
        gl.uniform3f(self.at[name], (n >> 16 & 255) / 255, (n >> 8 & 255) / 255, (n & 255) / 255);
      });
    };
    canvas.addEventListener('webglcontextlost', function (event) { event.preventDefault(); });
    canvas.addEventListener('webglcontextrestored', function () { if (self.build() && self.restored) self.restored(); });
    return self.build() ? self : null;
  }

  // Owns the clock. It starts once most of the drawing is on screen and stops whenever it leaves.
  // Resolution steps down when frames run long, but only while stepping down helps, so a phone
  // that caps itself at 30 frames keeps its sharpness. If nothing helps, the drawing holds still.
  // A step draws into a corner of the canvas and stretches it, because resizing the canvas itself
  // reallocates it mid-animation and can leave it blank in WebKit.
  const STEPS = [2, 1.5, 1, 0.75];
  function animate(canvas, options, scene) {
    let visible = false, begun = false, paused = !!options.still, held = false;
    let frame = 0, clock = 0, last = 0, step = 0, locked = false, before = 0, spent = 0, frames = 0;

    function density(at) { return Math.min(window.devicePixelRatio || 1, STEPS[at]); }
    function resize() {
      const across = canvas.clientWidth, down = canvas.clientHeight;
      if (!across || !down) return;
      const w = Math.round(across * density(0)), h = Math.round(down * density(0));
      if (canvas.width !== w || canvas.height !== h) { canvas.width = w; canvas.height = h; }
      sharpen();
      scene.arrange(across, down);
    }
    function sharpen() {
      const share = density(step) / density(0), w = Math.round(canvas.width * share), h = Math.round(canvas.height * share);
      scene.gl.viewport(0, 0, w, h);
      canvas.style.transform = share < 1 ? 'scale(' + canvas.width / w + ',' + canvas.height / h + ')' : '';
    }
    function paint() { scene.draw(clock); }
    function redraw() { if (!frame || paused || held) paint(); }

    function judge(gap, target) {
      if (gap > 400) return;
      spent += gap; frames++;
      if (frames < 20) return;
      const average = spent / frames;
      spent = frames = 0;
      if (average > 85) { held = true; clock = Math.max(clock, scene.end); step = 0; sharpen(); return; }
      if (locked) return;
      if (before && average > before * 0.88) { step--; locked = true; before = 0; sharpen(); return; }
      if (average > target * 1.45 && step < STEPS.length - 1) {
        before = average;
        do step++; while (step < STEPS.length - 1 && STEPS[step] >= (window.devicePixelRatio || 1));
        sharpen();
      } else before = 0;
    }
    function tick(now) {
      frame = 0;
      const gap = now - last, target = touch && clock > scene.end ? 33.3 : 16.7;
      if (gap > target - 5) {
        last = now;
        clock += Math.min(0.05, gap / 1000);
        judge(gap, target);
        paint();
      }
      schedule();
    }
    function schedule() {
      if (!frame && !paused && !held && visible && begun && !document.hidden) frame = requestAnimationFrame(tick);
    }
    function wake() { last = performance.now(); spent = frames = 0; schedule(); }

    new IntersectionObserver(function (entries) {
      const entry = entries[entries.length - 1], screen = entry.rootBounds ? entry.rootBounds.height : window.innerHeight;
      visible = entry.isIntersecting;
      if (entry.intersectionRatio >= 0.7 || entry.intersectionRect.height > screen * 0.7) begun = true;
      if (visible) wake();
    }, { threshold: [0, 0.1, 0.2, 0.3, 0.4, 0.5, 0.6, 0.7, 0.8, 0.9, 1] }).observe(canvas);
    document.addEventListener('visibilitychange', wake);
    new ResizeObserver(function () { resize(); redraw(); }).observe(canvas);
    const recolor = function () { scene.recolor(); redraw(); };
    new MutationObserver(recolor).observe(document.documentElement, { attributes: true, attributeFilter: ['data-theme'] });
    window.matchMedia('(prefers-color-scheme: light)').addEventListener('change', recolor);
    scene.restored(function () { scene.recolor(); resize(); redraw(); });

    if (options.still) clock = scene.end;
    scene.recolor();
    resize();
    paint();
    return {
      redraw: redraw,
      pause: function (value) { paused = value; if (!paused) wake(); },
      replay: function () { clock = 0; held = false; begun = true; paint(); wake(); },
      quality: function () { return { ratio: density(step), held: held, clock: clock }; }
    };
  }

  /* The box */
  const SIDE = 50, SLABS = 40, OPEN = 37, SPREAD = 1.25, YAW = Math.PI / 4, TILT = 0.5, THICK = 0.86, GAP = (1 - THICK) / 2;
  const COUNT = Math.log(1e6) / Math.log(SIDE * SIDE * SLABS);   // the counter climbs from 1 to a million while the cells grow
  const NAME = 0.3, GROW = 2.5, END = GROW + 3.3;   // seconds: a part is named every NAME, then the agent holds until GROW

  // The same integer hash in GLSL and JavaScript, so a label reads the state that is drawn.
  function scramble(h) {
    h ^= h >>> 16; h = Math.imul(h, 0x7feb352d);
    h ^= h >>> 15; h = Math.imul(h, 0x846ca68b);
    h ^= h >>> 16; return h >>> 0;
  }
  function chance(a, b) {
    return (scramble(Math.imul(a, 0x9e3779b1) ^ scramble((b + 0x632be5ab) | 0)) >>> 8) / 16777216;
  }

  const BOX_VERTEX = `#version 300 es
  precision highp float;
  layout(location=0) in vec4 a_corner;   // back from the front corner along x and z, down, face
  uniform vec3 u_extent;                 // cells along x, slabs, cells along z
  uniform vec4 u_place;                  // scale x, scale y, center x, center y
  uniform float u_open, u_focus, u_yaw;
  out vec3 v_at;
  flat out int v_face, v_slab;
  flat out float v_gap;
  float drop(float slab) { return slab + u_open / (1.0 + exp(-(slab - 0.5 - u_focus) / ${SPREAD})); }
  void main() {
    float top = drop(float(gl_InstanceID));
    v_gap = gl_InstanceID == 0 ? 1000.0 : top - drop(float(gl_InstanceID) - 1.0) - 1.0;
    v_at = vec3(a_corner.x * u_extent.x, a_corner.y * u_extent.z, a_corner.z);
    v_face = int(a_corner.w);
    v_slab = gl_InstanceID;
    vec3 p = vec3(u_extent.x * 0.5 - v_at.x, (u_extent.y + u_open) * 0.5 - top - a_corner.z * mix(1.0, ${THICK}, clamp(u_extent.y - 1.0, 0.0, 1.0)), u_extent.z * 0.5 - v_at.y);
    float across = p.x * cos(u_yaw) - p.z * sin(u_yaw), toward = p.x * sin(u_yaw) + p.z * cos(u_yaw);
    vec2 screen = vec2(across, p.y * ${Math.cos(TILT)} - toward * ${Math.sin(TILT)});
    gl_Position = vec4(screen * u_place.xy + u_place.zw, -(toward * ${Math.cos(TILT)} + p.y * ${Math.sin(TILT)}) / 400.0, 1.0);
  }`;

  const BOX_FRAGMENT = `#version 300 es
  precision highp float;
  precision highp int;
  in vec3 v_at;
  flat in int v_face, v_slab;
  flat in float v_gap;
  uniform vec3 u_extent, u_idle, u_work, u_wait, u_pick, u_ground;
  uniform float u_time, u_solo;          // solo: 1 for a single agent, 0 once it has neighbours
  uniform int u_picked;
  out vec4 color;
  uint scramble(uint h) { h ^= h >> 16; h *= 0x7feb352du; h ^= h >> 15; h *= 0x846ca68bu; h ^= h >> 16; return h; }
  float chance(int a, int b) { return float(scramble(uint(a) * 0x9e3779b1u ^ scramble(uint(b) + 0x632be5abu)) >> 8) / 16777216.0; }
  float heat(vec3 c) {
    c *= 2.0;                            // status() doubles its coordinates to match
    float drift = sin(c.x * 0.083 + u_time * 0.06 + 1.7 * sin(c.y * 0.11)) * sin(c.z * 0.071 - u_time * 0.05 + 1.3 * sin(c.x * 0.05 + c.y * 0.06));
    return 0.018 + 0.34 * pow(max(drift, 0.0), 1.6);
  }
  void main() {
    vec2 at = v_face == 0 ? v_at.xy : v_face == 1 ? v_at.yz : v_at.xz;
    ivec2 back = ivec2(clamp(floor(v_at.xy), vec2(0.0), max(vec2(0.0), ceil(u_extent.xz) - 1.0)));
    if (v_face == 1) back.x = 0;
    if (v_face == 2) back.y = 0;
    int cell = back.x + back.y * ${SIDE} + v_slab * ${SIDE * SIDE};

    float turn = u_time / (5.0 + 9.0 * chance(cell, 1)) + chance(cell, 2);
    float roll = chance(cell, int(floor(turn)) + 10), along = fract(turn);
    float limit = heat(vec3(float(back.x), float(v_slab), float(back.y)));
    float level = smoothstep(0.0, 0.07, along) * smoothstep(1.0, 0.93, along) * smoothstep(0.0, 0.01, limit - roll);
    float waiting = step(roll, limit * 0.11);
    if (cell == 0) { level = 1.0; waiting = 0.0; }

    // Gaps fall only between neighbours, as wide as the gap between slabs, so outer edges stay flush.
    vec2 span = v_face == 0 ? u_extent.xz : v_face == 1 ? u_extent.zy : u_extent.xy;
    vec2 width = fwidth(at);
    at = clamp(at, vec2(0.0), span);     // edge smoothing can sample just outside a face
    vec2 before = fract(at), after = 1.0 - before;
    before = mix(before, vec2(1.0), lessThan(at, vec2(1.0)));
    after = mix(after, vec2(1.0), greaterThanEqual(floor(at), ceil(span) - 1.0));
    vec2 cover = smoothstep(${GAP} - width * 0.6, ${GAP} + width * 0.6, min(before, after));
    cover = mix(cover, vec2(${THICK}), smoothstep(0.45, 1.0, width));
    float mask = cover.x * (v_face == 0 ? cover.y : 1.0);

    float light = v_face == 0 ? 1.0 : v_face == 1 ? 0.28 : 0.66;
    float shade = 1.0;
    if (v_face == 0 && v_slab > 0) shade = mix(0.12, 1.0, exp(-min(v_at.x, v_at.y) / (max(v_gap, 0.0) * 1.9 + 0.4)));
    vec3 body = mix(u_ground, u_idle, 0.12 + 0.3 * light);
    vec3 idle = mix(u_ground, u_idle, 0.32 + 0.68 * light);
    vec3 busy = mix(u_work, u_wait, waiting) * mix(0.78 + 0.22 * light, 0.56 + 0.44 * light, u_solo);
    vec3 tone = cell == u_picked ? u_pick : mix(idle, busy, level);
    color = vec4(mix(mix(u_ground, u_idle, 0.16), mix(body, tone, mask), mix(shade, 1.0, level * 0.6)), 1.0);
  }`;

  function box(canvas, options) {
    const paint = painter(canvas, BOX_VERTEX, BOX_FRAGMENT, function (gl) {
      const corners = [];
      const face = function (a, b, c, d, id) { [a, b, c, b, d, c].forEach(function (v) { corners.push(v[0], v[1], v[2], id); }); };
      face([0, 0, 0], [1, 0, 0], [0, 1, 0], [1, 1, 0], 0);
      face([0, 0, 0], [0, 1, 0], [0, 0, 1], [0, 1, 1], 1);
      face([0, 0, 0], [1, 0, 0], [0, 0, 1], [1, 0, 1], 2);
      gl.bindBuffer(gl.ARRAY_BUFFER, gl.createBuffer());
      gl.bufferData(gl.ARRAY_BUFFER, new Float32Array(corners), gl.STATIC_DRAW);
      gl.enableVertexAttribArray(0);
      gl.vertexAttribPointer(0, 4, gl.FLOAT, false, 0, 0);
    });
    if (!paint) return null;
    const gl = paint.gl, cosT = Math.cos(TILT), sinT = Math.sin(TILT);
    let width = 1, height = 1, area = null, view = null, pointer = null, picked = -1, now = 0, last = 0, focus = 0, lift = 0, drawing = false;

    // One agent, then a row, a sheet and the whole box. Room is the height kept free for opening it, so
    // the box never changes size under the pointer.
    function sizes(time) {
      const grow = function (start, length, cells) { return Math.pow(cells, ease((time - start) / length)); };
      return { x: grow(GROW, 0.9, SIDE), z: grow(GROW + 1.1, 0.9, SIDE), y: grow(GROW + 2.2, 1.1, SLABS), room: OPEN * ease((time - GROW - 2.2) / 1.1) };
    }
    function drop(i) { return i + view.open / (1 + Math.exp(-(i - 0.5 - focus) / SPREAD)); }

    function draw(time) {
      drawing = true;
      const size = sizes(time), elapsed = Math.max(0, time - last);
      const yaw = YAW + 0.08 * ease((time - GROW) / (END - GROW));
      const flat = (size.x + size.z) * Math.SQRT1_2;
      const wide = flat * 1.03, tall = (size.y + size.room) * cosT + flat * sinT;
      const unit = Math.min(area.width / wide, area.height / tall, area.first);
      const cx = area.x + area.width / 2, cy = area.y + area.height / 2;
      // It opens at the pointer at once, then follows it. While the clock stands still, it jumps instead.
      if (pointer) {
        const target = clamp(SLABS / 2 + (pointer.y - cy) / unit * (SLABS + OPEN) / tall, SLABS * 0.03, SLABS * 0.97);
        focus = lift && elapsed ? focus + (target - focus) * (1 - Math.exp(-elapsed * 4.5)) : target;
      }
      lift = elapsed ? clamp(lift + (pointer ? elapsed : -elapsed) / 0.6, 0, 1) : pointer ? 1 : 0;
      last = time;
      now = time + 40;
      const open = OPEN * ease(lift), half = ((size.y + open) * cosT + flat * sinT) * unit / 2;
      view = { unit: unit, yaw: yaw, open: open, cx: cx, cy: cy, top: cy - half, bottom: cy + half };
      picked = pointer ? hit(pointer.x, pointer.y) : -1;
      gl.uniform3f(paint.at.extent, size.x, size.y, size.z);
      gl.uniform4f(paint.at.place, 2 * unit / width, 2 * unit / height, 2 * cx / width - 1, 1 - 2 * cy / height);
      gl.uniform1f(paint.at.open, open);
      gl.uniform1f(paint.at.solo, 1 - ease((size.x - 1) / 3));
      gl.uniform1f(paint.at.focus, focus);
      gl.uniform1f(paint.at.yaw, yaw);
      gl.uniform1f(paint.at.time, now);
      gl.uniform1i(paint.at.picked, picked);
      gl.clear(gl.COLOR_BUFFER_BIT | gl.DEPTH_BUFFER_BIT);
      gl.drawArraysInstanced(gl.TRIANGLES, 0, 18, Math.ceil(size.y - 0.001));
      options.onFrame({
        count: Math.round(Math.pow(size.x * size.y * size.z, COUNT)),
        beat: options.still || time > GROW - 0.3 ? 0 : Math.min(3, Math.floor(time / NAME))
      });
      drawing = false;
    }

    // Lays page text flat on the first cube's faces: top, left, right.
    function faces() {
      const u = Math.min(area.width / 1.4566, area.height / (cosT + Math.SQRT2 * sinT), area.first), h = Math.SQRT1_2;
      const cx = area.x + area.width / 2, cy = area.y + area.height / 2;
      const point = function (x, y, z) { return [cx + u * h * (x - z), cy - u * (y * cosT - h * (x + z) * sinT)]; };
      const lay = function (from, right, down) {
        return { size: u, matrix: [right[0] - from[0], right[1] - from[1], down[0] - from[0], down[1] - from[1]].map(function (v) { return v / u; }).concat(from) };
      };
      return [
        lay(point(-0.5, 0.5, -0.5), point(0.5, 0.5, -0.5), point(-0.5, 0.5, 0.5)),
        lay(point(-0.5, 0.5, 0.5), point(0.5, 0.5, 0.5), point(-0.5, -0.5, 0.5)),
        lay(point(0.5, 0.5, 0.5), point(0.5, 0.5, -0.5), point(0.5, -0.5, 0.5))
      ];
    }

    function status(cell) {
      if (cell === 0) return 'working';
      const turn = now / (5 + 9 * chance(cell, 1)) + chance(cell, 2), roll = chance(cell, Math.floor(turn) + 10);
      const x = cell % SIDE * 2, z = Math.floor(cell / SIDE) % SIDE * 2, y = Math.floor(cell / SIDE / SIDE) * 2;
      const drift = Math.sin(x * 0.083 + now * 0.06 + 1.7 * Math.sin(y * 0.11)) * Math.sin(z * 0.071 - now * 0.05 + 1.3 * Math.sin(x * 0.05 + y * 0.06));
      const limit = 0.018 + 0.34 * Math.pow(Math.max(drift, 0), 1.6);
      return roll < limit * 0.11 ? 'waiting' : roll < limit ? 'working' : 'idle';
    }

    // Casts the pointer onto each slab's three visible faces and keeps the nearest hit.
    function hit(px, py) {
      const half = SIDE / 2, sx = (px - view.cx) / view.unit, sy = -(py - view.cy) / view.unit;
      const c = Math.cos(view.yaw), s = Math.sin(view.yaw);
      let best = -Infinity, cell = -1;
      const consider = function (x, y, z, slab) {
        const bx = half - x, bz = half - z;
        if (bx < -0.01 || bz < -0.01 || bx >= SIDE || bz >= SIDE) return;
        const near = (x * s + z * c) * cosT + y * sinT;
        if (near <= best) return;
        best = near;
        cell = Math.max(0, Math.floor(bx)) + Math.max(0, Math.floor(bz)) * SIDE + slab * SIDE * SIDE;
      };
      for (let i = 0; i < SLABS; i++) {
        const top = (SLABS + view.open) / 2 - drop(i), toward = (top * cosT - sy) / sinT;
        consider(sx * c + toward * s, top, toward * c - sx * s, i);
        const zx = (half * c - sx) / s, yx = (sy + (half * s + zx * c) * sinT) / cosT;
        if (yx <= top && yx >= top - THICK) consider(half, yx, zx, i);
        const xz = (sx + half * s) / c, yz = (sy + (xz * s + half * c) * sinT) / cosT;
        if (yz <= top && yz >= top - THICK) consider(xz, yz, half, i);
      }
      return cell;
    }

    const runner = animate(canvas, options, {
      gl: gl, end: END, draw: draw,
      arrange: function (w, h) { width = w; height = h; area = options.area(w, h); options.onFaces(faces()); },
      recolor: function () {
        paint.colors({ idle: '--field-idle', work: '--field-work', wait: '--field-wait', pick: '--field-pick', ground: '--field-ground' });
      },
      restored: function (callback) { paint.restored = callback; }
    });
    return {
      pause: runner.pause, replay: runner.replay, quality: runner.quality,
      pick: function (px, py) {
        // Touching the box opens it, and it stays open while the pointer is near.
        const near = px !== null && last >= END && Math.abs(px - view.cx) < SIDE * view.unit * 0.8 && py > view.top - 20 && py < view.bottom + 20;
        const before = pointer;
        pointer = near && (before || hit(px, py) >= 0) ? { x: px, y: py } : null;
        if ((pointer || before) && !drawing) runner.redraw();
        const cell = pointer ? hit(px, py) : -1;
        return cell < 0 ? null : { index: cell, x: px, y: py - 6, status: status(cell) };
      }
    };
  }

  /* The flag: the logo's mast and four stripes, in tenths of a logo unit from the mast's foot */
  const FLAG_VERTEX = `#version 300 es
  precision highp float;
  layout(location=0) in vec4 a_vertex;   // x, y, distance along the cloth, cloth flag
  uniform vec4 u_place;
  uniform float u_time;
  uniform vec3 u_work, u_mast;
  out vec3 v_color;
  void main() {
    float u = a_vertex.z, cloth = a_vertex.w;
    float gust = 0.5 + 0.5 * sin(sin(0.35 + u_time * 0.21) * 2.2 - u_time * 0.75);
    float phase = u * 5.4 - u_time * 3.1 + 1.0, lift = u * (0.4 + 0.6 * gust);
    vec2 p = a_vertex.xy;
    p.y += cloth * (sin(phase) * 0.13 * lift - u * u * 0.14 * (1.0 - gust));
    p.x -= cloth * u * (0.05 + 0.06 * (0.5 + 0.5 * cos(phase * 0.5)));
    gl_Position = vec4(p * u_place.xy + u_place.zw, 0.0, 1.0);
    v_color = mix(u_mast, u_work * (1.0 + cos(phase) * lift * 0.3), cloth);
  }`;
  const FLAG_FRAGMENT = `#version 300 es
  precision mediump float;
  in vec3 v_color;
  out vec4 color;
  void main() { color = vec4(v_color, 1.0); }`;
  const STRIPES = [[2.0, 1.76, 13, 11.4], [1.68, 1.44, 10.87, 9.27], [1.36, 1.12, 9.27, 10.87], [1.04, 0.8, 11.4, 13]];

  function flag(canvas, options) {
    let vertices = 0;
    const paint = painter(canvas, FLAG_VERTEX, FLAG_FRAGMENT, function (gl) {
      const out = [], segments = 48;
      const quad = function (a, b, c, d) { out.push.apply(out, a.concat(b, c, b, d, c)); };
      quad([0.13, 0, 0, 0], [0.3, 0, 0, 0], [0.13, 2.1, 0, 0], [0.3, 2.1, 0, 0]);
      STRIPES.forEach(function (stripe) {
        const at = function (k, y, length) { const run = k / segments * length; return [0.3 + run / 10, y, run / 13, 1]; };
        for (let k = 0; k < segments; k++) {
          quad(at(k, stripe[1], stripe[3]), at(k + 1, stripe[1], stripe[3]), at(k, stripe[0], stripe[2]), at(k + 1, stripe[0], stripe[2]));
        }
      });
      vertices = out.length / 4;
      gl.bindBuffer(gl.ARRAY_BUFFER, gl.createBuffer());
      gl.bufferData(gl.ARRAY_BUFFER, new Float32Array(out), gl.STATIC_DRAW);
      gl.enableVertexAttribArray(0);
      gl.vertexAttribPointer(0, 4, gl.FLOAT, false, 0, 0);
    });
    if (!paint) return null;
    const gl = paint.gl;
    return animate(canvas, options, {
      gl: gl, end: 0,
      arrange: function (w, h) {
        const unit = Math.min(h * 0.92 / 2.1, w * 0.94 / 1.65);
        gl.uniform4f(paint.at.place, 2 * unit / w, 2 * unit / h, -1.6 * unit / w, -1);
      },
      draw: function (time) {
        gl.uniform1f(paint.at.time, time + 4);
        gl.clear(gl.COLOR_BUFFER_BIT | gl.DEPTH_BUFFER_BIT);
        gl.drawArrays(gl.TRIANGLES, 0, vertices);
      },
      recolor: function () { paint.colors({ work: '--field-work', mast: '--ink' }); },
      restored: function (callback) { paint.restored = callback; }
    });
  }

  window.LegateScenes = { box: box, flag: flag };
})();
