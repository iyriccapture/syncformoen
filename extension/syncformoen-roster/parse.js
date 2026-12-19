// Pure parser for the registration list (no DOM). content.js hands it one plain object per <tr>
// holding only the four whitelisted attributes plus the row date (missing ones are null), and
// today's local date. Adapted from the ClinicOffline Cent extension (v0.9.54). ES2017 for
// Cent Browser's Chromium 67.
var SyncForMoenRoster = (function () {
  'use strict';

  var MAX_ROWS = 500;
  var FIELDS = ['cusname', 'cusno', 'cusbirthday', 'doctor', 'ddate'];

  function pad2(n) { return (n < 10 ? '0' : '') + n; }

  // Today's local date as yyyy-MM-dd, built by hand: the ISO string of a Date is UTC and
  // would give yesterday before 08:00 in Taiwan.
  function localToday(now) {
    var d = now || new Date();
    return d.getFullYear() + '-' + pad2(d.getMonth() + 1) + '-' + pad2(d.getDate());
  }

  function text(value) { return typeof value === 'string' ? value.trim() : ''; }

  function isGregorianDate(value) {
    var m = /^(\d{4})-(\d{2})-(\d{2})$/.exec(value);
    if (!m) return false;
    var y = +m[1], mo = +m[2], d = +m[3];
    if (mo < 1 || mo > 12 || d < 1) return false;
    var days = [31, (y % 4 === 0 && y % 100 !== 0) || y % 400 === 0 ? 29 : 28, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31];
    return d <= days[mo - 1];
  }

  // "13:30 30" -> {time: '13:30', minutes: 30}. Anything else gives an empty time and null minutes.
  function parseSchedule(value) {
    var m = /^\s*(\d{1,2}):(\d{2})(?:\s+(\d{1,3}))?\s*$/.exec(typeof value === 'string' ? value : '');
    if (!m || +m[1] > 23 || +m[2] > 59) return { time: '', minutes: null };
    var minutes = m[3] ? +m[3] : null;
    return { time: pad2(+m[1]) + ':' + m[2], minutes: minutes && minutes <= 600 ? minutes : null };
  }

  // Each clinic runs 樂晴 on its own LAN address, so the extension is not tied to one IP: it only works on
  // private-network hosts (10.x, 172.16-31.x, 192.168.x, localhost) and never on an internet site.
  function isPrivateHost(host) {
    if (host === 'localhost') return true;
    var m = /^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})$/.exec(typeof host === 'string' ? host : '');
    if (!m) return false;
    var a = +m[1], b = +m[2];
    if (+m[1] > 255 || +m[2] > 255 || +m[3] > 255 || +m[4] > 255) return false;
    return a === 10 || a === 127 || (a === 172 && b >= 16 && b <= 31) || (a === 192 && b === 168);
  }

  // Returns {status, rows, count, other, undated}:
  //   'empty'      no patient rows;
  //   'unreadable' patient-like rows exist but none has a readable data-ddate;
  //   'notToday'   rows exist but none is for today;
  //   'tooMany'    more than 500 rows for today;
  //   'ok'         rows holds today's rows as {name, no, birthday, doctor, time, minutes}.
  // A row without a name is dropped: the picker cannot show it.
  function parseRows(rowAttrMaps, todayIso) {
    var rows = [], other = 0, undated = 0, seen = 0, today = 0;
    for (var i = 0; i < rowAttrMaps.length; i++) {
      var a = rowAttrMaps[i] || {};
      var present = 0;
      for (var f = 0; f < FIELDS.length; f++) if (typeof a[FIELDS[f]] === 'string') present++;
      if (present === 0) continue;
      seen++;
      if (typeof a.ddate !== 'string' || !isGregorianDate(text(a.ddate))) { undated++; continue; }
      if (text(a.ddate) !== todayIso) { other++; continue; }
      today++;
      var name = text(a.cusname);
      if (!name) continue;
      var sch = parseSchedule(a.sch);
      rows.push({ name: name, no: text(a.cusno), birthday: text(a.cusbirthday), doctor: text(a.doctor), time: sch.time, minutes: sch.minutes });
    }
    var status = 'ok';
    if (seen === 0) status = 'empty';
    else if (undated === seen) status = 'unreadable';
    else if (today === 0 || rows.length === 0) status = 'notToday';
    else if (rows.length > MAX_ROWS) status = 'tooMany';
    return { status: status, rows: status === 'ok' ? rows : [], count: rows.length, other: other, undated: undated };
  }

  return { parseRows: parseRows, parseSchedule: parseSchedule, isPrivateHost: isPrivateHost, localToday: localToday, isGregorianDate: isGregorianDate, MAX_ROWS: MAX_ROWS };
})();
