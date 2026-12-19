// Content script on the registration system (樂晴, on the clinic's LAN; each clinic has its own address). It reads today's rows of
// #main_tb_register, keeping only name, 病編, birthday, doctor, the row date and its scheduled time, and hands them
// to the background page, which alone talks to 連動軟體. Nothing is stored; other attributes of
// the row (the phone among them) are never read. Adapted from the ClinicOffline Cent extension.
// ES2017 for Chromium 67.
(function () {
  'use strict';
  if (window.__syncForMoenRosterStarted) return;
  // Only the clinic's own registration system on the local network; any other site is left alone.
  if (!SyncForMoenRoster.isPrivateHost(location.hostname)) return;
  window.__syncForMoenRosterStarted = true;

  var TBODY_ID = 'main_tb_register';
  var ATTRS = ['data-cusname', 'data-cusno', 'data-cusbirthday', 'data-doctor', 'data-ddate'];
  var DEBOUNCE_MS = 1500;
  var RESEND_MS = 60000;
  var ACQUIRE_MS = 3000;
  var NO_LIST_AFTER_MS = 10000;

  var startedAt = Date.now();
  var observed = null;
  var observer = null;
  var debounceTimer = 0;
  var stopped = false;
  var noListSentAt = 0;

  function post(message) {
    if (stopped) return;
    try {
      chrome.runtime.sendMessage(message);
    } catch (e) {
      // The extension was reloaded or removed: this page's copy can no longer reach it.
      stop();
    }
  }

  function stop() {
    stopped = true;
    if (observer) observer.disconnect();
    clearTimeout(debounceTimer);
    clearInterval(resendTimer);
    clearInterval(acquireTimer);
  }

  // 看診時間：<td data-name="sch_time">13:30 30</td>（時間、分鐘數）。只讀這一格的文字。
  var SCHEDULE_CELL = 'td[data-name="sch_time"]';

  function readRow(tr) {
    var cell = tr.querySelector(SCHEDULE_CELL);
    return {
      sch: cell ? cell.textContent : null,
      cusname: tr.getAttribute(ATTRS[0]),
      cusno: tr.getAttribute(ATTRS[1]),
      cusbirthday: tr.getAttribute(ATTRS[2]),
      doctor: tr.getAttribute(ATTRS[3]),
      ddate: tr.getAttribute(ATTRS[4])
    };
  }

  function collectAndSend() {
    var tbody = document.getElementById(TBODY_ID);
    if (!tbody) return;
    var maps = [];
    var children = tbody.children;
    for (var i = 0; i < children.length; i++) {
      if (children[i].tagName === 'TR') maps.push(readRow(children[i]));
    }
    var today = SyncForMoenRoster.localToday();
    var result = SyncForMoenRoster.parseRows(maps, today);
    var stats = { count: result.count, other: result.other, undated: result.undated };
    if (result.status !== 'ok') {
      post({ kind: 'rosterProblem', problem: result.status, stats: stats });
      return;
    }
    post({ kind: 'rosterList', payload: { v: 1, date: today, rows: result.rows }, stats: stats });
  }

  function schedule() {
    clearTimeout(debounceTimer);
    debounceTimer = setTimeout(collectAndSend, DEBOUNCE_MS);
  }

  // Watches the current tbody; when the page replaces it, the new one is observed instead.
  function acquire() {
    var tbody = document.getElementById(TBODY_ID);
    if (tbody === observed) {
      if (!tbody && Date.now() - startedAt >= NO_LIST_AFTER_MS && Date.now() - noListSentAt >= RESEND_MS) {
        noListSentAt = Date.now();
        post({ kind: 'rosterNoList' });
      }
      return;
    }
    if (observer) observer.disconnect();
    observed = tbody;
    if (!tbody) return;
    observer = observer || new MutationObserver(schedule);
    observer.observe(tbody, { childList: true, subtree: true, attributes: true, attributeFilter: ATTRS });
    schedule();
  }

  var acquireTimer = setInterval(acquire, ACQUIRE_MS);
  var resendTimer = setInterval(function () { if (observed) collectAndSend(); }, RESEND_MS);
  acquire();
})();
