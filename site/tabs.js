// SPDX-License-Identifier: Apache-2.0
// Code in tabs, on the showcase and in the documentation. A block can offer two choices at once,
// such as data-tab="OpenAI, F#". A choice applies to every block on every page.
(function () {
  'use strict';

  const all = function (selector, from) { return Array.from((from || document).querySelectorAll(selector)); };
  const make = function (tag, props) { return Object.assign(document.createElement(tag), props); };

  let saved = [];
  try { saved = (localStorage.getItem('legate-tab') || '').split(', ').filter(Boolean); } catch (_) { /* Tabs still work when storage is unavailable. */ }

  const groups = all('.tabs').map(function (element) {
    const tabs = all('.tab', element), names = tabs.map(function (tab) { return tab.dataset.tab.split(', '); });
    const sets = names[0].map(function (_, i) { return Array.from(new Set(names.map(function (parts) { return parts[i]; }))); });
    return { element: element, tabs: tabs, sets: sets, chosen: names[0].slice() };
  });

  const show = function (group) {
    group.tabs.forEach(function (tab) { tab.hidden = tab.dataset.tab !== group.chosen.join(', '); });
    all('.tab-row button', group.element).forEach(function (button) {
      const on = group.chosen.includes(button.textContent);
      button.setAttribute('aria-selected', on);
      button.tabIndex = on ? 0 : -1;
    });
  };

  const choose = function (name) {
    groups.forEach(function (group) {
      const at = group.sets.findIndex(function (set) { return set.includes(name); });
      if (at < 0) return;
      group.chosen[at] = name;
      show(group);
    });
  };

  groups.forEach(function (group) {
    const row = make('div', { className: 'tab-row' });
    group.sets.forEach(function (set) {
      const list = make('div', { className: 'tab-set' });
      list.setAttribute('role', 'tablist');
      set.forEach(function (name) {
        const button = make('button', { type: 'button', textContent: name });
        button.setAttribute('role', 'tab');
        button.addEventListener('click', function () {
          const before = button.getBoundingClientRect().top;
          choose(name);
          window.scrollBy({ top: button.getBoundingClientRect().top - before, behavior: 'instant' });
          saved = saved.filter(function (other) { return !set.includes(other); }).concat(name);
          try { localStorage.setItem('legate-tab', saved.join(', ')); } catch (_) { /* Not kept, still works. */ }
        });
        list.append(button);
      });
      list.addEventListener('keydown', function (event) {
        const step = event.key === 'ArrowRight' ? 1 : event.key === 'ArrowLeft' ? -1 : 0;
        if (!step) return;
        const buttons = all('button', list), next = buttons[(buttons.indexOf(document.activeElement) + step + buttons.length) % buttons.length];
        next.focus(); next.click();
      });
      row.append(list);
    });
    group.tabs.forEach(function (tab) {
      tab.setAttribute('role', 'tabpanel');
      tab.setAttribute('aria-label', tab.dataset.tab);
    });
    group.element.prepend(row);
    show(group);
  });
  saved.forEach(choose);
})();
