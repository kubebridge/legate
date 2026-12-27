// SPDX-License-Identifier: Apache-2.0
// Draws Legate standards (the logo's mast and four-stripe flag) with WebGL 2.
// LegateField.legion: a field of standards, one per session, in formation.
// LegateField.single: one large standard.
(function () {
  'use strict';

  const VERTEX = `#version 300 es
  precision highp float;
  layout(location=0) in vec4 a_vertex;   // x, y, distance along the cloth, cloth flag
  layout(location=1) in vec3 i_place;    // x, z, scale
  layout(location=2) in vec4 i_state;    // working, waiting, picked, seed
  uniform vec4 u_lens;                   // focal x, focal y, camera height, horizon
  uniform vec2 u_origin;
  uniform float u_time, u_front, u_far, u_fog;
  uniform vec3 u_idle, u_work, u_wait, u_mast, u_ground, u_pick;
  out vec3 v_color;
  void main() {
    float d = distance(i_place.xy, u_origin);
    float grow = clamp((u_front - d) / (d * 0.35 + 2.0), 0.0, 1.0);
    if (grow <= 0.0) { gl_Position = vec4(2.0, 2.0, 2.0, 1.0); v_color = vec3(0.0); return; }
    grow = 1.0 - pow(1.0 - grow, 3.0);

    float u = a_vertex.z, cloth = a_vertex.w, s = i_place.z;
    float gust = 0.5 + 0.5 * sin(i_place.x * 0.05 - u_time * 0.75 + sin(i_place.y * 0.035 + u_time * 0.21) * 2.2);
    float phase = u * 5.4 - u_time * 3.1 + i_state.w * 6.283 + i_place.x * 0.1;
    float lift = u * (0.4 + 0.6 * gust);
    vec2 p = a_vertex.xy;
    p.y += cloth * (sin(phase) * 0.13 * lift - u * u * 0.14 * (1.0 - gust));
    p.x -= cloth * u * (0.05 + 0.06 * (0.5 + 0.5 * cos(phase * 0.5)));
    p.x = mix(p.x, mix(0.3, p.x, grow), cloth);
    p.y *= grow;
    p *= s * (1.0 + 0.12 * i_state.z);

    float x = i_place.x + p.x - 0.8 * s, z = i_place.y;
    gl_Position = vec4(x * u_lens.x, (p.y - u_lens.z) * u_lens.y + u_lens.w * z, z - 2.0, z);

    float busy = max(i_state.x, i_state.y);
    vec3 dye = mix(mix(u_idle, u_work, i_state.x), u_wait, i_state.y);
    dye = mix(dye, u_pick, i_state.z * (1.0 - busy));
    dye *= 1.0 + cos(phase) * lift * 0.3;
    vec3 color = mix(u_mast, dye, cloth);
    float fog = (1.0 - exp(-max(z - 14.0, 0.0) * 3.4 / u_far)) * u_fog;
    v_color = mix(color, u_ground, fog * (1.0 - 0.35 * busy * cloth));
  }`;

  const FRAGMENT = `#version 300 es
  precision mediump float;
  in vec3 v_color;
  out vec4 color;
  void main() { color = vec4(v_color, 1.0); }`;

  // Logo geometry, in tenths of a logo unit with the mast foot at the origin.
  const STRIPES = [
    [7.0, 9.4, 13.0, 11.4],
    [10.2, 12.6, 10.87, 9.27],
    [13.4, 15.8, 9.27, 10.87],
    [16.6, 19.0, 11.4, 13.0]
  ];

  function standard(segments, mast) {
    const out = [];
    const quad = function (a, b, c, d) { out.push.apply(out, a.concat(b, c, b, d, c)); };
    quad([0.3 - mast, 0, 0, 0], [0.3, 0, 0, 0], [0.3 - mast, 2.1, 0, 0], [0.3, 2.1, 0, 0]);
    STRIPES.forEach(function (stripe) {
      const top = (27 - stripe[0]) / 10, bottom = (27 - stripe[1]) / 10;
      const at = function (k, y, length) {
        const run = k / segments * length;
        return [0.3 + run / 10, y, run / 13, 1];
      };
      for (let k = 0; k < segments; k++) {
        quad(at(k, bottom, stripe[3]), at(k + 1, bottom, stripe[3]), at(k, top, stripe[2]), at(k + 1, top, stripe[2]));
      }
    });
    return new Float32Array(out);
  }

  function distantStandard() {
    const out = [];
    const quad = function (a, b, c, d) { out.push.apply(out, a.concat(b, c, b, d, c)); };
    quad([0.18, 0, 0, 0], [0.3, 0, 0, 0], [0.18, 2.1, 0, 0], [0.3, 2.1, 0, 0]);
    quad([0.3, 0.8, 0, 1], [1.5, 0.8, 1, 1], [0.3, 2.0, 0, 1], [1.5, 2.0, 1, 1]);
    return new Float32Array(out);
  }

  function hex(value) {
    const n = parseInt(value.trim().slice(1), 16);
    return [(n >> 16 & 255) / 255, (n >> 8 & 255) / 255, (n & 255) / 255];
  }

  function createRenderer(canvas) {
    const gl = canvas.getContext('webgl2', { alpha: true, antialias: true, powerPreference: 'high-performance' });
    if (!gl) return null;
    const program = gl.createProgram();
    [[gl.VERTEX_SHADER, VERTEX], [gl.FRAGMENT_SHADER, FRAGMENT]].forEach(function (part) {
      const shader = gl.createShader(part[0]);
      gl.shaderSource(shader, part[1]);
      gl.compileShader(shader);
      gl.attachShader(program, shader);
    });
    gl.linkProgram(program);
    if (!gl.getProgramParameter(program, gl.LINK_STATUS)) {
      console.warn('Legate field:', gl.getProgramInfoLog(program));
      return null;
    }
    gl.useProgram(program);
    gl.enable(gl.DEPTH_TEST);
    gl.depthFunc(gl.LEQUAL);
    gl.clearColor(0, 0, 0, 0);

    const uniforms = {};
    ['lens', 'origin', 'time', 'front', 'far', 'fog', 'idle', 'work', 'wait', 'mast', 'ground', 'pick'].forEach(function (name) {
      uniforms[name] = gl.getUniformLocation(program, 'u_' + name);
    });
    const placeBuffer = gl.createBuffer(), stateBuffer = gl.createBuffer();

    function batch(vertices) {
      const buffer = gl.createBuffer(), vao = gl.createVertexArray();
      gl.bindBuffer(gl.ARRAY_BUFFER, buffer);
      gl.bufferData(gl.ARRAY_BUFFER, vertices, gl.STATIC_DRAW);
      return {
        size: vertices.length / 4, count: 0,
        range: function (from, to) {
          this.count = Math.max(0, to - from);
          gl.bindVertexArray(vao);
          gl.bindBuffer(gl.ARRAY_BUFFER, buffer);
          gl.enableVertexAttribArray(0);
          gl.vertexAttribPointer(0, 4, gl.FLOAT, false, 0, 0);
          gl.bindBuffer(gl.ARRAY_BUFFER, placeBuffer);
          gl.enableVertexAttribArray(1);
          gl.vertexAttribPointer(1, 3, gl.FLOAT, false, 12, from * 12);
          gl.vertexAttribDivisor(1, 1);
          gl.bindBuffer(gl.ARRAY_BUFFER, stateBuffer);
          gl.enableVertexAttribArray(2);
          gl.vertexAttribPointer(2, 4, gl.UNSIGNED_BYTE, true, 4, from * 4);
          gl.vertexAttribDivisor(2, 1);
        },
        draw: function () {
          if (!this.count) return;
          gl.bindVertexArray(vao);
          gl.drawArraysInstanced(gl.TRIANGLES, 0, this.size, this.count);
        }
      };
    }

    return {
      gl: gl, uniforms: uniforms, batch: batch,
      places: function (data) { gl.bindBuffer(gl.ARRAY_BUFFER, placeBuffer); gl.bufferData(gl.ARRAY_BUFFER, data, gl.STATIC_DRAW); },
      states: function (data) { gl.bindBuffer(gl.ARRAY_BUFFER, stateBuffer); gl.bufferData(gl.ARRAY_BUFFER, data, gl.DYNAMIC_DRAW); },
      colors: function (mast) {
        const style = getComputedStyle(document.documentElement);
        ['idle', 'work', 'wait', 'mast', 'ground', 'pick'].forEach(function (name) {
          gl.uniform3fv(uniforms[name], hex(style.getPropertyValue(mast && name === 'mast' ? mast : '--field-' + name)));
        });
      },
      size: function (width, height, limit) {
        const ratio = Math.min(window.devicePixelRatio || 1, limit || (width < 700 ? 1.75 : 2));
        canvas.width = Math.round(width * ratio);
        canvas.height = Math.round(height * ratio);
        gl.viewport(0, 0, canvas.width, canvas.height);
      }
    };
  }

  // Runs draw(time) while the element is on screen, the tab is visible and motion is allowed.
  function loop(element, draw) {
    let visible = false, paused = false, stopped = false, frame = 0, clock = 0, last = 0;
    function tick(now) {
      frame = 0;
      clock += Math.min(0.05, (now - last) / 1000);
      last = now;
      draw(clock);
      schedule();
    }
    function schedule() {
      if (frame || paused || stopped || !visible || document.hidden) return;
      frame = requestAnimationFrame(tick);
    }
    function wake() { last = performance.now(); schedule(); }
    const watcher = new IntersectionObserver(function (entries) {
      visible = entries[entries.length - 1].isIntersecting;
      if (visible) wake();
    });
    watcher.observe(element);
    document.addEventListener('visibilitychange', wake);
    return {
      redraw: function () { if (!frame && !stopped) draw(clock); },
      stop: function () { stopped = true; cancelAnimationFrame(frame); watcher.disconnect(); document.removeEventListener('visibilitychange', wake); },
      pause: function (value) { paused = value; if (!paused) wake(); }
    };
  }

  function onThemeChange(callback) {
    const system = window.matchMedia('(prefers-color-scheme: light)'), watcher = new MutationObserver(callback);
    watcher.observe(document.documentElement, { attributes: true, attributeFilter: ['data-theme'] });
    system.addEventListener('change', callback);
    return function () { watcher.disconnect(); system.removeEventListener('change', callback); };
  }

  // Browsers cap live WebGL contexts, so a replaced drawing gives its context back.
  function release(canvas) {
    const context = canvas.getContext('webgl2'), extension = context && context.getExtension('WEBGL_lose_context');
    if (extension) extension.loseContext();
  }

  function legion(canvas, options) {
    const renderer = createRenderer(canvas);
    if (!renderer) return null;
    const gl = renderer.gl, uniforms = renderer.uniforms;
    const COUNT = options.count, CAMERA = 6.2, BUSY = Math.round(COUNT * 0.07);
    const places = new Float32Array(COUNT * 3), states = new Uint8Array(COUNT * 4);
    const near = renderer.batch(standard(10, 0.1)), middle = renderer.batch(standard(3, 0.11)), far = renderer.batch(distantStandard());
    const busy = [];
    let slow = 0, limit = 0, last = 0;
    let width = 0, height = 0, horizon = 0, focal = 1, depth = 1, picked = -1, pickable = 0;

    for (let i = 0; i < COUNT; i++) states[i * 4 + 3] = Math.random() * 255;
    states[0] = 255;

    function assign(task, now, stagger) {
      if (task.index) { states[task.index * 4] = 0; states[task.index * 4 + 1] = 0; }
      // A quarter of the turns land in the front ranks, where they can be read.
      do {
        const span = Math.random() < 0.02 ? 900 : COUNT - 1;
        task.index = 1 + Math.floor(Math.random() * span);
      } while (states[task.index * 4] || states[task.index * 4 + 1]);
      task.waiting = Math.random() < 0.1;
      task.length = (task.waiting ? 7 : 3) + Math.random() * 7;
      task.start = now - (stagger ? Math.random() * task.length : 0);
      states[task.index * 4 + (task.waiting ? 1 : 0)] = 1;
    }
    for (let i = 0; i < BUSY; i++) { busy.push({ index: 0 }); assign(busy[i], 0, true); }

    function work(now) {
      for (let i = 0; i < BUSY; i++) {
        const task = busy[i], age = now - task.start;
        if (age > task.length) { assign(task, now, false); continue; }
        const level = Math.min(1, age / 0.45, (task.length - age) / 0.45);
        states[task.index * 4 + (task.waiting ? 1 : 0)] = 1 + level * 254;
      }
    }

    function arrange() {
      const box = canvas.getBoundingClientRect();
      if (!box.width || !box.height) return;
      width = box.width; height = box.height;
      horizon = options.horizon();
      const ground = height - horizon;
      focal = Math.max(width * 0.78, ground * 1.7);
      const start = focal * CAMERA / ground;
      const reach = width / focal / 2;
      let n = 1, row = 0, z = start * 0.86;
      places.set([0, start * 1.1, options.leadScale || 1.75], 0);
      while (n < COUNT) {
        const half = z * reach + 2;
        for (let c = 0; n < COUNT; c++) {
          const x = 3.1 + c * 2.5 + Math.floor(c / 10) * 2.6;
          if (x > half) break;
          places.set([x + 0.8, z, 1], n * 3); n++;
          if (n < COUNT) { places.set([-x, z, 1], n * 3); n++; }
        }
        row++;
        z += 2.7 + (row % 8 === 0 ? 4.2 : 0);
      }
      depth = z;
      let a = 1, b = 1;
      while (a < COUNT && places[a * 3 + 1] < focal / 20) a++;
      b = a;
      while (b < COUNT && places[b * 3 + 1] < focal / 6) b++;
      pickable = a;
      renderer.places(places);
      renderer.states(states);
      near.range(0, a); middle.range(a, b); far.range(b, COUNT);
      renderer.size(width, height, limit);
      gl.uniform4f(uniforms.lens, 2 * focal / width, 2 * focal / height, CAMERA, 1 - 2 * horizon / height);
      gl.uniform2f(uniforms.origin, places[0], places[1]);
      gl.uniform1f(uniforms.far, depth);
      gl.uniform1f(uniforms.fog, 1);
    }

    const still = options.still;
    // Drops to one device pixel per CSS pixel when frames keep running long.
    function watch(now) {
      if (now - last > 28 && now - last < 200) slow++; else if (slow) slow--;
      last = now;
      if (slow > 40 && !limit) { limit = 1; arrange(); }
    }
    function draw(time) {
      watch(performance.now());
      work(time);
      renderer.states(states);
      const p = still ? 1 : Math.min(1, Math.max(0, time - 0.45) / 2.6);
      gl.uniform1f(uniforms.time, still ? 4 : time + 4);
      gl.uniform1f(uniforms.front, p >= 1 ? 1e6 : 1 + depth * 1.5 * Math.pow(p, 3.4));
      gl.clear(gl.COLOR_BUFFER_BIT | gl.DEPTH_BUFFER_BIT);
      near.draw(); middle.draw(); far.draw();
    }

    renderer.colors();
    arrange();
    const runner = loop(canvas, draw);
    if (still) runner.pause(true);
    draw(0);
    const resize = new ResizeObserver(function () { arrange(); runner.redraw(); });
    resize.observe(canvas);
    const unwatch = onThemeChange(function () { renderer.colors(); runner.redraw(); });

    return {
      pause: runner.pause,
      destroy: function () { runner.stop(); resize.disconnect(); unwatch(); release(canvas); },
      // Finds the nearest standard under a point on the canvas.
      pick: function (px, py) {
        let found = -1, spot = null;
        if (px >= 0 && py > horizon - 120) {
          for (let i = 0; i < pickable; i++) {
            const z = places[i * 3 + 1], s = places[i * 3 + 2], unit = focal / z;
            const left = width / 2 + (places[i * 3] - 0.8 * s) * unit;
            const foot = horizon + CAMERA * unit, top = foot - 2.1 * s * unit;
            if (px >= left - 2 && px <= left + 1.6 * s * unit + 2 && py >= top - 2 && py <= foot) {
              if (found < 0 || z < places[found * 3 + 1]) { found = i; spot = { x: left + 0.8 * s * unit, y: top }; }
            }
          }
        }
        if (found !== picked) {
          if (picked >= 0) states[picked * 4 + 2] = 0;
          if (found >= 0) states[found * 4 + 2] = 255;
          picked = found;
          runner.redraw();
        }
        if (found < 0) return null;
        const at = found * 4;
        return { index: found, x: spot.x, y: spot.y, status: states[at + 1] ? 'waiting' : states[at] ? 'working' : 'idle' };
      }
    };
  }

  function single(canvas, options) {
    const renderer = createRenderer(canvas);
    if (!renderer) return null;
    const gl = renderer.gl, uniforms = renderer.uniforms, flag = renderer.batch(standard(48, 0.17));

    function arrange() {
      const box = canvas.getBoundingClientRect();
      if (!box.width || !box.height) return;
      renderer.places(new Float32Array([0, 10, 1]));
      renderer.states(new Uint8Array([255, 0, 0, 40]));
      flag.range(0, 1);
      renderer.size(box.width, box.height);
      const unit = Math.min(box.height * 0.92 / 2.1, box.width * 0.94 / 1.65);
      const focal = unit * 10;
      gl.uniform4f(uniforms.lens, 2 * focal / box.width, 2 * focal / box.height, 0, -1);
      gl.uniform2f(uniforms.origin, 0, 10);
      gl.uniform1f(uniforms.far, 100);
      gl.uniform1f(uniforms.fog, 0);
      gl.uniform1f(uniforms.front, 1e6);
    }
    function draw(time) {
      gl.uniform1f(uniforms.time, options.still ? 4 : time);
      gl.clear(gl.COLOR_BUFFER_BIT | gl.DEPTH_BUFFER_BIT);
      flag.draw();
    }
    renderer.colors('--ink');
    arrange();
    const runner = loop(canvas, draw);
    if (options.still) runner.pause(true);
    draw(0);
    new ResizeObserver(function () { arrange(); runner.redraw(); }).observe(canvas);
    onThemeChange(function () { renderer.colors('--ink'); runner.redraw(); });
    return { pause: runner.pause };
  }

  window.LegateField = { legion: legion, single: single, tools: { loop: loop, onThemeChange: onThemeChange, hex: hex, release: release } };
})();
