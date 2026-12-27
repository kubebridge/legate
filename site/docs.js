// SPDX-License-Identifier: Apache-2.0
// The documentation's extras: search, copy buttons, tabs, the contents marker and the API filter.
(function () {
  'use strict';

  const all = function (selector, from) { return Array.from((from || document).querySelectorAll(selector)); };
  const make = function (tag, props) { return Object.assign(document.createElement(tag), props); };
  const remembered = function (key) { try { return localStorage.getItem(key); } catch (_) { return null; } };
  const remember = function (key, value) { try { localStorage.setItem(key, value); } catch (_) { /* Not kept, still works. */ } };

  /* Tabs: one choice of language applies to every block on every page */
  const groups = all('.tabs');
  const choose = function (name) {
    groups.forEach(function (group) {
      const tabs = all('.tab', group);
      if (!tabs.some(function (tab) { return tab.dataset.tab === name; })) return;
      tabs.forEach(function (tab) { tab.hidden = tab.dataset.tab !== name; });
      all('.tab-row button', group).forEach(function (button) {
        const on = button.textContent === name;
        button.setAttribute('aria-selected', on);
        button.tabIndex = on ? 0 : -1;
      });
    });
  };
  groups.forEach(function (group) {
    const row = make('div', { className: 'tab-row' });
    row.setAttribute('role', 'tablist');
    all('.tab', group).forEach(function (tab) {
      const button = make('button', { type: 'button', textContent: tab.dataset.tab });
      button.setAttribute('role', 'tab');
      tab.setAttribute('role', 'tabpanel');
      tab.setAttribute('aria-label', tab.dataset.tab);
      button.addEventListener('click', function () {
        const before = button.getBoundingClientRect().top;
        choose(tab.dataset.tab);
        window.scrollBy({ top: button.getBoundingClientRect().top - before, behavior: 'instant' });
        remember('legate-tab', tab.dataset.tab);
      });
      row.append(button);
    });
    row.addEventListener('keydown', function (event) {
      const step = event.key === 'ArrowRight' ? 1 : event.key === 'ArrowLeft' ? -1 : 0;
      if (!step) return;
      const buttons = all('button', row), next = buttons[(buttons.indexOf(document.activeElement) + step + buttons.length) % buttons.length];
      next.focus(); next.click();
    });
    group.prepend(row);
    choose(group.querySelector('.tab').dataset.tab);
  });
  if (remembered('legate-tab')) choose(remembered('legate-tab'));

  /* Copy */
  all('figure.code').forEach(function (figure) {
    const button = make('button', { type: 'button', className: 'copy', textContent: 'Copy' });
    button.addEventListener('click', function () {
      navigator.clipboard.writeText(figure.querySelector('code').textContent + '\n').then(function () {
        button.textContent = 'Copied';
        setTimeout(function () { button.textContent = 'Copy'; }, 1600);
      });
    });
    figure.append(button);
  });

  /* Mark where the reader is in the page's contents, and keep the side list where it was */
  const items = all('.toc li'), headings = items.map(function (item) {
    return document.getElementById(decodeURIComponent(item.firstElementChild.hash.slice(1)));
  });
  if (items.length) {
    let waiting = false, here = null;
    const mark = function () {
      waiting = false;
      let index = -1;
      headings.forEach(function (heading, i) { if (heading && heading.getBoundingClientRect().top < 140) index = i; });
      const atEnd = window.innerHeight + window.scrollY > document.documentElement.scrollHeight - 4;
      if (atEnd && window.scrollY > 0) index = items.length - 1;
      const next = items[index] || null;
      if (next === here) return;
      if (here) here.classList.remove('here');
      if (next) { next.classList.add('here'); next.scrollIntoView({ block: 'nearest' }); }
      here = next;
    };
    window.addEventListener('scroll', function () { if (!waiting) { waiting = true; requestAnimationFrame(mark); } }, { passive: true });
    mark();
  }
  const current = document.querySelector('.side [aria-current]'), side = document.getElementById('side');
  if (current && side.scrollHeight > side.clientHeight) side.scrollTop = current.offsetTop - side.clientHeight / 2;
  all('.toc-small a').forEach(function (link) { link.addEventListener('click', function () { link.closest('details').open = false; }); });

  /* API filter */
  const filter = document.querySelector('.filter');
  if (filter) {
    const input = make('input', { type: 'search', placeholder: 'Filter types by name', autocomplete: 'off' });
    input.setAttribute('aria-label', 'Filter types by name');
    input.addEventListener('input', function () {
      const wanted = input.value.trim().toLowerCase();
      all('.package').forEach(function (part) {
        all('.types', part).forEach(function (list) {
          all('li', list).forEach(function (item) { item.hidden = !item.firstElementChild.textContent.toLowerCase().includes(wanted); });
          list.hidden = list.previousElementSibling.hidden = !list.querySelector('li:not([hidden])');
        });
        part.hidden = !part.querySelector('li:not([hidden])');
      });
    });
    filter.append(input);
  }

  /* Search */
  const root = document.body.dataset.docs;
  let entries = null, dialog = null, input = null, list = null, note = null;

  // Rare words count for more, and a word in the text counts only where a word begins.
  const rank = function (query) {
    const words = query.toLowerCase().split(/\s+/).filter(Boolean), byName = /[a-z][A-Z]/.test(query);
    const starts = words.map(function (word) { return new RegExp('(?<![a-z0-9])' + word.replace(/[.*+?^${}()|[\]\\]/g, '\\$&'), 'g'); });
    const place = function (name, i) { return words[i].length < 4 ? name.search(starts[i]) : name.indexOf(words[i]); };
    const hits = entries.map(function (entry) {
      return words.map(function (word, i) {
        const title = place(entry.title, i), heading = place(entry.heading, i), text = (entry.text.match(starts[i]) || []).length;
        return (title < 0 ? 0 : entry.title === word ? 60 : title === 0 ? 24 : 14) + (heading < 0 ? 0 : heading === 0 ? 20 : 12) + 3 * Math.min(text, 5);
      });
    });
    const weights = words.map(function (word, i) { return Math.log(1 + entries.length / (1 + hits.filter(function (hit) { return hit[i]; }).length)); });
    return entries.map(function (entry, n) {
      if (hits[n].includes(0)) return { entry: entry, score: 0 };
      let score = hits[n].reduce(function (sum, points, i) { return sum + points * weights[i]; }, 0);
      if (!entry.heading && words.some(function (word, i) { return place(entry.title, i) >= 0; })) score *= 1.5;
      // A guide answers a question better than a type does, unless a type was asked for by name.
      if (entry.api && !byName && entry.title !== words.join('')) score *= 0.2;
      return { entry: entry, score: score };
    }).filter(function (hit) { return hit.score > 0; }).sort(function (a, b) { return b.score - a.score; }).slice(0, 20);
  };

  const marked = function (text, words) {
    const parts = document.createDocumentFragment();
    const pattern = new RegExp('(' + words.map(function (w) { return w.replace(/[.*+?^${}()|[\]\\]/g, '\\$&'); }).join('|') + ')', 'gi');
    text.split(pattern).forEach(function (piece, i) { parts.append(i % 2 ? make('mark', { textContent: piece }) : piece); });
    return parts;
  };

  const select = function (item) {
    all('[aria-selected]', list).forEach(function (other) { other.removeAttribute('aria-selected'); });
    if (item) { item.setAttribute('aria-selected', 'true'); item.scrollIntoView({ block: 'nearest' }); }
  };

  const show = function () {
    const words = input.value.toLowerCase().split(/\s+/).filter(Boolean);
    list.replaceChildren();
    note.hidden = !words.length || !entries;
    if (!words.length || !entries) return;
    const found = rank(input.value.trim());
    note.hidden = found.length > 0;
    note.textContent = 'Nothing found for “' + input.value.trim() + '”.';
    found.forEach(function (hit) {
      const raw = hit.entry.raw, link = make('a', { href: root + raw[0] }), name = make('strong');
      name.append(marked(raw[2] || raw[1], words));
      link.append(name);
      if (raw[2] || hit.entry.api) link.append(make('span', { textContent: raw[2] ? raw[1] : 'API reference' }));
      const at = Math.max(0, Math.min.apply(null, words.map(function (w) { const i = hit.entry.text.indexOf(w); return i < 0 ? Infinity : i; }).concat(raw[3].length)));
      const from = at > 40 && at < raw[3].length ? raw[3].indexOf(' ', at - 40) + 1 : 0;
      const line = make('small');
      line.append(marked(raw[3].slice(from, from + 160), words));
      link.append(line);
      const item = make('li');
      item.append(link);
      item.addEventListener('mousemove', function () { select(item); });
      list.append(item);
    });
    select(list.firstElementChild);
  };

  const open = function () {
    if (!dialog) {
      dialog = make('dialog', { className: 'search' });
      dialog.setAttribute('aria-label', 'Search the docs');
      input = make('input', { type: 'text', placeholder: 'Search the docs', autocomplete: 'off', spellcheck: false });
      input.setAttribute('aria-label', 'Search the docs');
      list = make('ul'); note = make('p', { hidden: true });
      dialog.append(input, list, note);
      document.body.append(dialog);
      input.addEventListener('input', show);
      dialog.addEventListener('click', function (event) { if (event.target === dialog || event.target.closest('a')) dialog.close(); });
      dialog.addEventListener('keydown', function (event) {
        const now = list.querySelector('[aria-selected]');
        if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
          event.preventDefault();
          const next = now && (event.key === 'ArrowDown' ? now.nextElementSibling : now.previousElementSibling);
          if (next) select(next);
        } else if (event.key === 'Enter' && now) {
          event.preventDefault(); now.firstElementChild.click();
        }
      });
      fetch(root + 'search.json?v=' + document.body.dataset.version).then(function (response) { return response.json(); }).then(function (rows) {
        entries = rows.map(function (raw) {
          return { raw: raw, api: raw[0].startsWith('api/') && raw[0] !== 'api/index.html', title: raw[1].toLowerCase(), heading: raw[2].toLowerCase(), text: raw[3].toLowerCase() };
        });
        show();
      }).catch(function () { note.hidden = false; note.textContent = 'Search could not load. Check your connection and try again.'; });
    }
    dialog.showModal();
    input.select();
  };

  all('.find').forEach(function (button) { button.hidden = false; button.addEventListener('click', open); });
  document.addEventListener('keydown', function (event) {
    const typing = /^(INPUT|TEXTAREA|SELECT)$/.test(document.activeElement.tagName);
    if ((event.key === '/' && !typing) || (event.key.toLowerCase() === 'k' && (event.ctrlKey || event.metaKey))) {
      event.preventDefault();
      if (!dialog || !dialog.open) open();
    }
  });
})();
