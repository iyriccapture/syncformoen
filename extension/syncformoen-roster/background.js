// Persistent background page: the only place that talks to the native host (連動軟體 itself).
// It forwards today's list from the content script, sets the badge and keeps the last status in
// memory for the popup. Names never leave this page except to the host; nothing is stored.
// ES2017 for Chromium 67.
'use strict';

var HOST = 'tw.syncformoen.roster';
var MAX_BYTES = 256 * 1024;
var REPLY_TIMEOUT_MS = 15000;
var SOURCE_STALE_MS = 150000;
var QUIET = ['idle', 'noList', 'empty', 'notToday'];
var GREEN = '#2e7d32', GREY = '#757575', RED = '#c62828';

// Read by popup.js. Holds counts and times only, never a row.
var RosterState = { status: 'idle', lastSentAt: 0, rows: 0, message: '' };

var lastListAt = 0;
var inFlight = false;
var queued = null;
var sendGen = 0;

function badgeFor(status) {
  if (status === 'accepted') return { text: '✓', color: GREEN };
  if (status === 'notRunning' || status === 'notInstalled') return { text: '…', color: GREY };
  if (QUIET.indexOf(status) >= 0) return { text: '', color: GREY };
  return { text: '!', color: RED };
}

function setStatus(status, message) {
  RosterState.status = status;
  RosterState.message = message || '';
  var b = badgeFor(status);
  chrome.browserAction.setBadgeBackgroundColor({ color: b.color });
  chrome.browserAction.setBadgeText({ text: b.text });
}

function errorStatus(message) {
  if (/not found/i.test(message)) return 'notInstalled';
  if (/forbidden/i.test(message)) return 'forbidden';
  if (/exited/i.test(message)) return 'notRunning';
  return 'hostError';
}

function send(payload) {
  if (inFlight) { queued = payload; return; }
  inFlight = true;
  var gen = ++sendGen;
  var watchdog = 0;
  function finish(status, message) {
    if (!inFlight || gen !== sendGen) return;
    inFlight = false;
    clearTimeout(watchdog);
    RosterState.lastSentAt = Date.now();
    RosterState.rows = payload.rows.length;
    setStatus(status, message);
    if (queued) { var next = queued; queued = null; send(next); }
  }
  watchdog = setTimeout(function () { finish('hostError', ''); }, REPLY_TIMEOUT_MS);
  chrome.runtime.sendNativeMessage(HOST, payload, function (reply) {
    var err = chrome.runtime.lastError;
    if (err) { finish(errorStatus(err.message || ''), ''); return; }
    if (!reply || typeof reply.status !== 'string') { finish('hostError', ''); return; }
    var message = typeof reply.message === 'string' ? reply.message.slice(0, 200) : '';
    finish(['accepted', 'notRunning', 'rejected'].indexOf(reply.status) >= 0 ? reply.status : 'hostError', message);
  });
}

chrome.runtime.onMessage.addListener(function (message, sender) {
  if (!message || !sender || !sender.tab || sender.id !== chrome.runtime.id) return;
  var host = '';
  try { host = new URL(sender.url || sender.tab.url || '').hostname; } catch (e) { return; }
  if (!SyncForMoenRoster.isPrivateHost(host)) return;
  if (message.kind === 'rosterList' && message.payload && message.payload.v === 1 && Array.isArray(message.payload.rows)) {
    var payload = { v: 1, date: message.payload.date, rows: message.payload.rows };
    if (new TextEncoder().encode(JSON.stringify(payload)).length > MAX_BYTES) { setStatus('tooLarge'); return; }
    lastListAt = Date.now();
    send(payload);
  } else if (message.kind === 'rosterProblem' && (message.problem === 'unreadable' || message.problem === 'tooMany')) {
    setStatus(message.problem);
  } else if (Date.now() - lastListAt > SOURCE_STALE_MS) {
    // Another frame or tab still showing the list keeps the badge it earned.
    setStatus(message.kind === 'rosterNoList' ? 'noList' : (message.problem === 'notToday' ? 'notToday' : 'empty'));
  }
});

setInterval(function () {
  if (!inFlight && QUIET.indexOf(RosterState.status) < 0 && Date.now() - lastListAt > SOURCE_STALE_MS) setStatus('idle');
}, 30000);
setStatus('idle');
