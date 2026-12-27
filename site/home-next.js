// SPDX-License-Identifier: Apache-2.0
(function () {
  'use strict';

  const $ = function (id) { return document.getElementById(id); };
  const still = window.matchMedia('(prefers-reduced-motion: reduce)').matches;

  /* The hero: one agent, then a box of a million */
  const hero = document.querySelector('.hero'), stage = document.querySelector('.stage'), canvas = $('box');
  const tag = $('tag'), count = $('count'), faces = $('faces'), motion = $('motion'), replay = $('replay');
  const narrow = window.matchMedia('(max-width: 960px)');
  let pointer = null, paused = false, release = 0, shown = 0;

  const box = window.LegateScenes.box(canvas, {
    still: still,
    area: function (width, height) {
      const pad = parseFloat(getComputedStyle(document.querySelector('.hero-copy')).paddingLeft);
      return narrow.matches
        ? { x: pad, y: 32, width: width - pad * 2, height: height - 132, first: Math.min(230, width * 0.52) }
        : { x: 0, y: 8, width: width - pad - 80, height: height - 60, first: Math.min(270, width * 0.42) };
    },
    onFaces: function (list) {
      list.forEach(function (face, i) {
        faces.children[i].style.cssText = 'width:' + face.size + 'px;height:' + face.height + 'px;font-size:' + face.size * 0.13 + 'px;transform:matrix(' + face.matrix.join(',') + ')';
      });
    },
    onFrame: function (state) {
      stage.dataset.beat = state.beat;
      if (state.count !== shown) {
        shown = state.count;
        count.classList.toggle('single', shown === 1);
        count.firstElementChild.textContent = shown === 1 ? 'One agent' : shown.toLocaleString('en-US');
        count.lastElementChild.textContent = shown === 1 ? 'with its own inbox, history and workspace' : 'agents, one box';
      }
      if (pointer) look();
    }
  });
  const flag = window.LegateScenes.flag($('flag'), { still: still });
  if (!box) document.documentElement.classList.add('no-field');

  const owners = ['Linden Freight', 'Harbour Dental', 'Okafor & Sons', 'Northgate Clinic', 'Billing API', 'Mobile app',
    'Search rewrite', 'Data warehouse', 'Month-end close', 'Supplier onboarding', 'Nightly backup check', 'Contract renewals'];
  const doing = {
    working: ['reading a customer thread', 'running the test suite', 'matching invoices', 'drafting a reply', 'editing three files', 'searching the docs'],
    waiting: ['waiting for approval to send a refund', 'waiting for approval to run a command', 'asking which region to use'],
    idle: ['idle since this morning', 'idle since yesterday', 'idle for 12 minutes', 'idle since Tuesday']
  };
  function describe(found) {
    const phrases = doing[found.status];
    tag.firstElementChild.textContent = owners[found.index * 7 % owners.length];
    tag.lastElementChild.textContent = phrases[found.index * 5 % phrases.length];
    tag.hidden = false;
    const half = tag.offsetWidth / 2, edge = 12;
    const x = Math.max(half + edge, Math.min(hero.clientWidth - half - edge, found.x + stage.offsetLeft));
    tag.style.transform = 'translate(' + Math.round(x - half) + 'px,' + Math.round(found.y + stage.offsetTop - tag.offsetHeight - 10) + 'px)';
  }
  // The box moves under a still pointer, so this runs on every frame while something is pointed at.
  function look() {
    if (!box) return;
    const found = pointer ? box.pick(pointer.x, pointer.y) : box.pick(null, null);
    if (found) describe(found); else tag.hidden = true;
  }
  function follow(event) {
    clearTimeout(release);
    const bounds = stage.getBoundingClientRect();
    pointer = { x: event.clientX - bounds.left, y: event.clientY - bounds.top };
    look();
  }
  function leave() { pointer = null; look(); }
  canvas.addEventListener('pointermove', follow);
  canvas.addEventListener('pointerdown', follow);
  canvas.addEventListener('pointerleave', function (event) {
    if (event.pointerType === 'touch') release = setTimeout(leave, 2600);
    else leave();
  });
  canvas.addEventListener('pointercancel', leave);

  function setPaused(value) {
    paused = value;
    motion.setAttribute('aria-pressed', String(paused));
    motion.textContent = paused ? 'Resume motion' : 'Pause motion';
    if (box) box.pause(paused);
    if (flag) flag.pause(paused);
  }
  motion.hidden = replay.hidden = still || !box;
  motion.addEventListener('click', function () { setPaused(!paused); });
  replay.addEventListener('click', function () {
    leave();
    if (paused) setPaused(false);
    stage.scrollIntoView({ block: 'nearest' });
    box.replay();
  });

  /* Copy buttons */
  document.querySelectorAll('[data-copy], [data-copy-from]').forEach(function (button) {
    const label = button.querySelector('.copy-label') || button;
    button.addEventListener('click', function () {
      const text = button.dataset.copy || $(button.dataset.copyFrom).textContent;
      navigator.clipboard.writeText(text).then(function () { label.textContent = 'Copied'; }, function () { label.textContent = 'Failed'; });
      setTimeout(function () { label.textContent = 'Copy'; }, 1600);
    });
  });

  /* Kill the process: a scripted session that follows Legate's recovery rules.
     Tool events are journaled together when a call settles, a pending approval
     outlives the process, and an interrupted turn restarts as a new attempt. */
  const lab = $('lab'), talk = $('talk'), events = $('events'), kill = $('kill');
  const RESTART_NOTE = 'The previous attempt was interrupted by a restart. Tool calls from the interrupted attempt were not replayed.';
  let epoch = 0, sequence = 0, attempt = 0, fixed = false, pending = null, finished = false, running = null, pid = 4182;

  function element(name, className, text) {
    const node = document.createElement(name);
    if (className) node.className = className;
    if (text !== undefined) node.textContent = text;
    return node;
  }
  function add(list, node) { list.appendChild(node); list.scrollTop = list.scrollHeight; return node; }
  function say(className, text) { return add(talk, element('p', 'said ' + className, text)); }
  function record(kind, name, detail) {
    const row = element('li', kind);
    row.append(element('span', '', String(++sequence)), element('span', '', name), element('small', '', detail || ''));
    add(events, row);
    $('journal-state').textContent = sequence + (sequence === 1 ? ' event' : ' events') + ' on disk';
  }
  function pause(ms) {
    const mine = epoch;
    return new Promise(function (resolve) { setTimeout(function () { if (mine === epoch) resolve(); }, ms); });
  }
  function status(state, text) {
    lab.dataset.process = state;
    $('process-state').textContent = text;
    kill.disabled = state !== 'running';
  }

  async function tool(name, argument, result, ms, settled) {
    const row = element('div', 'call'), outcome = element('em', '', 'running');
    row.append(element('b', '', name), element('span', '', argument), outcome);
    running = add(talk, row);
    await pause(ms);
    running = null;
    outcome.textContent = result;
    if (settled) settled();
    record('tool', 'toolCallStarted', name);
    record('tool', 'toolCallOutput', result);
    record('tool', 'toolCallCompleted');
  }
  async function speak(text) {
    say('agent', text);
    record('text', 'textDelta', text);
    await pause(900);
  }
  function finish() {
    record('done', 'turnCompleted');
    finished = true;
    const again = element('button', 'quiet', 'Run it again');
    again.type = 'button';
    again.addEventListener('click', begin);
    add(talk, again);
  }

  async function turn() {
    attempt++;
    record('turn', 'turnStarted', 'attempt ' + attempt);
    await pause(900);
    if (attempt === 1) await speak("I'll find where the totals get rounded.");
    else await speak(fixed ? "I'll check what's already changed." : "I'll start again from your request.");
    if (!fixed) {
      await tool('grep', 'Math.Round', '3 matches', 1500);
      await pause(700);
      await tool('edit_file', 'InvoiceTotal.cs', '1 line changed', 1700, function () { fixed = true; });
    } else {
      await tool('read_file', 'InvoiceTotal.cs', '64 lines', 1400);
      await pause(500);
      await speak('The fix is already in place, so the tests are next.');
    }
    await pause(700);
    record('asked', 'permissionRequested', 'exec');
    ask();
  }

  function ask() {
    const card = element('div', 'ask'), text = element('p', '', 'The agent wants to run '), choices = element('div', 'choices');
    text.append(element('code', '', 'dotnet test'));
    const yes = element('button', 'yes', 'Allow once'), no = element('button', 'no', 'Deny');
    yes.type = no.type = 'button';
    yes.addEventListener('click', function () { answer(true); });
    no.addEventListener('click', function () { answer(false); });
    choices.append(yes, no);
    card.append(text, choices);
    pending = add(talk, card);
  }

  async function answer(allowed) {
    if (!pending || lab.dataset.process !== 'running') return;
    pending.remove();
    pending = null;
    record('asked', 'permissionResolved', allowed ? 'AllowOnce' : 'Deny');
    talk.focus({ preventScroll: true });
    await tool('exec', 'dotnet test', allowed ? '42 passed' : 'denied', allowed ? 2200 : 300);
    await pause(600);
    await speak(allowed
      ? 'Fixed. Every line was rounded before adding up. Now the total is rounded once, after tax.'
      : "Understood. The fix is in InvoiceTotal.cs, but I haven't run the tests.");
    finish();
  }

  function begin() {
    epoch++;
    sequence = 0; attempt = 0; fixed = false; pending = null; finished = false; running = null;
    talk.replaceChildren();
    events.replaceChildren();
    status('running', 'Running');
    say('user', 'Invoice totals are off by a cent. Find out why and fix it.');
    pause(700).then(turn);
  }

  kill.addEventListener('click', async function () {
    epoch++;
    const last = sequence;
    $('cursor').textContent = String(last);
    status('dead', 'Killed');
    if (running) { running.lastElementChild.textContent = 'lost'; running = null; }
    await pause(1900);
    pid += 137 + Math.floor(Math.random() * 60);
    $('pid').textContent = String(pid);
    status('starting', 'Starting');
    await pause(1300);
    status('running', 'Running');
    add(events, element('li', 'joined', 'New process subscribed after event ' + last));
    if (finished) return;
    if (pending) { talk.scrollTop = talk.scrollHeight; return; }
    if (attempt) say('note', RESTART_NOTE);
    await pause(900);
    turn();
  });

  new IntersectionObserver(function (entries, observer) {
    if (!entries.some(function (entry) { return entry.isIntersecting; })) return;
    observer.disconnect();
    begin();
  }, { threshold: 0.35 }).observe(lab);

  /* Steering diagram plays once when it comes into view */
  const lanes = $('lanes');
  if (!still) {
    lanes.classList.add('armed');
    new IntersectionObserver(function (entries, observer) {
      if (!entries.some(function (entry) { return entry.isIntersecting; })) return;
      observer.disconnect();
      lanes.classList.add('play');
    }, { threshold: 0.4 }).observe(lanes);
  }

  /* Setups */
  const setups = {
    cli: {
      text: 'One process and one database file. Tools work in the folder you point them at, and there is no server to run.',
      machines: [['Your laptop', 1]], shared: []
    },
    service: {
      text: 'Many customers in one app. Postgres holds the sessions, S3 holds the files, and Docker keeps each workspace contained.',
      machines: [['Your server', 84]], shared: ['Postgres', 'S3']
    },
    cluster: {
      text: 'Sessions spread across nodes by ID, and Redis shares your model limits between them. If a node dies, another takes over its turns once the lease expires.',
      machines: [['Node 1', 48], ['Node 2', 48], ['Node 3', 48]], shared: ['Postgres', 'S3', 'Redis']
    }
  };
  function standards(count, offset) {
    let html = '';
    for (let i = 0; i < count; i++) {
      const roll = (i * 37 + offset * 11) % 100;
      const kind = count === 1 || roll < 12 ? 'is-working' : roll < 15 ? 'is-waiting' : 'is-idle';
      html += '<svg class="' + kind + '"><use href="#standard"/></svg>';
    }
    return html;
  }
  function show(name) {
    const setup = setups[name];
    $('setup-text').textContent = setup.text;
    $('machines').innerHTML = setup.machines.map(function (machine, i) {
      return '<div class="machine' + (machine[1] === 1 ? ' solo' : setup.machines.length > 1 ? ' node' : '') + '"><h4>' + machine[0] + '</h4><div>' + standards(machine[1], i) + '</div></div>';
    }).join('') + (setup.shared.length ? '<div class="shared">' + setup.shared.map(function (part) { return '<span>' + part + '</span>'; }).join('') + '</div>' : '');
    document.querySelectorAll('.parts li').forEach(function (item) {
      item.classList.toggle('on', item.dataset.for.split(' ').includes(name));
    });
  }
  document.querySelectorAll('.picker input').forEach(function (input) {
    input.addEventListener('change', function () { show(input.value); });
    if (input.checked) show(input.value);
  });
})();
