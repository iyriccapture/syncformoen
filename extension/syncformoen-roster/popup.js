// Toolbar popup: turns the background page's status into Chinese. Shows times and counts only,
// never a name or 病編. ES2017 for Chromium 67.
'use strict';

var TEXTS = {
  accepted: ['連動軟體已收到今天的名單', 'ok', ''],
  idle: ['還沒有送出過名單', 'wait', '請打開掛號系統的名單頁；已開著時請按 F5 重新整理。'],
  noList: ['這一頁不是掛號名單', 'wait', ''],
  empty: ['掛號名單目前沒有病人', 'wait', ''],
  notToday: ['畫面上的名單不是今天的', 'wait', '請切回今天的名單。'],
  notRunning: ['連動軟體沒有開啟', 'wait', '請打開連動軟體（右下角圖示）。'],
  notInstalled: ['連動軟體尚未登記到這個瀏覽器', 'wait', '請打開一次連動軟體，再按 F5。'],
  forbidden: ['連動軟體不認得這個擴充功能', 'bad', ''],
  rejected: ['連動軟體不接受這份名單', 'bad', ''],
  hostError: ['連動軟體沒有正常回覆', 'bad', ''],
  unreadable: ['讀不到掛號名單的欄位', 'bad', '掛號系統的畫面可能改了。'],
  tooMany: ['今天的名單超過 500 位，沒有送出', 'bad', ''],
  tooLarge: ['名單資料太大，沒有送出', 'bad', '']
};

function pad2(n) { return (n < 10 ? '0' : '') + n; }

chrome.runtime.getBackgroundPage(function (page) {
  var s = page && page.RosterState ? page.RosterState : { status: 'idle' };
  var t = TEXTS[s.status] || TEXTS.hostError;
  var title = document.getElementById('title');
  title.textContent = t[0];
  title.className = t[1];
  document.getElementById('detail').textContent = s.message || t[2];
  if (s.lastSentAt) {
    var d = new Date(s.lastSentAt);
    document.getElementById('meta').textContent = '上次送出 ' + pad2(d.getHours()) + ':' + pad2(d.getMinutes()) + '・今天名單 ' + s.rows + ' 位';
  }
});
