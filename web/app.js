// 網頁版（平板用）畫面。功能和電腦端主視窗一樣：送出下次預約通知、收到時跳出來、
// 依日期和診次看送出／收到紀錄，旁邊是診所電腦即時分享過來的今天掛號名單（只放記憶體）。

import {
  AFTER_PICKS, DURATION_PICKS, NOTE_PICKS, SESSION_TEXT, addDays, afterFrom, afterLast, cardKey, cardNotice, dateText, durationText, extraNote, fold, hasNote, hhmm, isCard, localIsoTimestamp, lookupId,
  maxAfter, mergeRosters, normalizeCode, parseIsoDate, patientMinutes, sessionOf, sessionOfMinutes,
  todayIso, toggleNote, unwrapClinicKey, whenText,
} from "./core.js";
import { RelayConnection } from "./connection.js";
import { Store } from "./store.js";

const $ = (id) => document.getElementById(id);
const log = (...a) => console.debug("[syncformoen]", ...a);

let store;
let config;
let conn;
let state = "offline";
let timelineDay = todayIso();
let followToday = true;
let session = "all";
let when = "date"; // "date"＝選日期、"custom"＝自己填幾週後，或 AFTER_PICKS 裡的一個快捷鍵
let cardsToday = new Set(); // 今天通知過寫卡的病人（自己送的、別台送來的都算）
const cardSentAt = new Map(); // 擋連點：剛剛才送過的病人
const rosters = new Map(); // 裝置 id → 那台電腦最新的名單
let viewMode = "full"; // full／compact：只在按右上角「縮小／放大」時切換，每台平板記住上次的畫面

main().catch((e) => {
  console.error(e);
  document.body.textContent = "網頁版無法啟動：" + e.message;
});

async function main() {
  if ("serviceWorker" in navigator) navigator.serviceWorker.register("/sw.js").catch(() => {});
  store = await Store.open();
  config = await store.config();
  if (config) startApp();
  else showSetup();
}

// ---------------------------------------------------------------------------
// 加入診所

function showSetup() {
  $("app").hidden = true;
  $("setup").hidden = false;
  $("joinRelay").value = location.origin;
  $("joinCode").addEventListener("input", (e) => {
    const v = e.target.value.toUpperCase();
    if (v !== e.target.value) e.target.value = v;
  });
  $("joinForm").onsubmit = async (e) => {
    e.preventDefault();
    const msg = $("joinMessage");
    const code = normalizeCode($("joinCode").value);
    const name = $("joinName").value.trim();
    if (!code) return setMessage(msg, "配對碼格式不對，應該是 8 個英文字母或數字", "error");
    if (!name) return setMessage(msg, "請幫這台平板取個名字", "error");
    const relayUrl = normalizeUrl($("joinRelay").value || location.origin);
    if (!relayUrl) return setMessage(msg, "中繼站網址格式不對", "error");

    $("joinButton").disabled = true;
    setMessage(msg, "加入中，大約需要幾秒…");
    try {
      const id = await lookupId(code);
      let res;
      try {
        res = await fetch(relayUrl + "/api/pairing/redeem", {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ lookupId: id, deviceName: name }),
        });
      } catch {
        throw new Error("連不上中繼站，請檢查網路");
      }
      const body = await res.json().catch(() => ({}));
      if (!res.ok) {
        if (body.error === "code_not_found") throw new Error("找不到這組配對碼，可能打錯、已過期（10 分鐘）或已經用過");
        if (body.error === "bad_name") throw new Error("名稱要 1 到 40 字");
        throw new Error(`中繼站回覆錯誤（${res.status}）`);
      }
      const key = await unwrapClinicKey(code, body.salt, body.wrappedKey);
      config = { relayUrl, clinicId: body.clinicId, deviceId: body.deviceId, token: body.token, deviceName: name, key };
      await store.saveConfig(config, Number(body.latestSeq ?? 0));
      $("setup").hidden = true;
      startApp();
    } catch (err) {
      setMessage(msg, err.message || "加入失敗", "error");
    } finally {
      $("joinButton").disabled = false;
    }
  };
  $("joinCode").focus();
}

function normalizeUrl(url) {
  let u = url.trim().replace(/\/+$/, "");
  if (!/^https?:\/\//i.test(u)) u = "https://" + u;
  try {
    return new URL(u).origin;
  } catch {
    return null;
  }
}

// ---------------------------------------------------------------------------
// 主畫面

async function startApp() {
  $("app").hidden = false;
  $("popupToggle").checked = await store.popupEnabled();
  showDeviceLabel();
  $("wakeToggle").checked = (await store.get("keepAwake")) === true;

  viewMode = (await store.get("viewMode")) === "compact" ? "compact" : "full";
  applyViewMode();
  $("modeButton").onclick = async () => {
    viewMode = document.body.classList.contains("compact") ? "full" : "compact";
    await store.set("viewMode", viewMode);
    applyViewMode();
  };

  wireTopbar();
  wireTimeline();
  wireForm();
  wireRoster();
  wireAudioUnlock();

  conn = new RelayConnection(config, store, log);
  conn.addEventListener("state", (e) => {
    state = e.detail;
    renderState();
  });
  conn.addEventListener("published", () => refresh());
  conn.addEventListener("notice", (e) => {
    onNotice(e.detail);
    refresh();
  });
  conn.addEventListener("roster", (e) => {
    rosters.set(e.detail.from, e.detail.roster);
    renderRoster();
  });
  conn.addEventListener("problem", (e) => setMessage($("formMessage"), e.detail, "error"));
  conn.start();

  if ($("wakeToggle").checked) keepAwake(true);
  store.pruneHistory().catch(() => {});
  renderState();
  refresh();
  // 過了午夜自動換到新的一天；每分鐘也順便確認畫面是最新的
  setInterval(() => {
    if (followToday && timelineDay !== todayIso()) setDay(todayIso());
    updateAfterDate();
  }, 60_000);
}

function showDeviceLabel() {
  $("deviceLabel").textContent = config.deviceName + ($("popupToggle").checked ? "" : "（不跳通知）");
}

async function renderState() {
  const dot = $("stateDot");
  dot.className = "dot " + state;
  const pending = await store.outboxCount();
  const text = state === "connected" ? "已連線" : state === "connecting" ? "連線中…" : "離線，網路恢復後會自動重連";
  $("stateLabel").textContent = text + (pending > 0 ? `（${pending} 則等待送出）` : "");
}

function wireTopbar() {
  $("popupToggle").onchange = async (e) => {
    await store.set("popupEnabled", e.target.checked);
    showDeviceLabel();
    if (e.target.checked) unlockAudio();
  };
  const menu = $("menu");
  $("menuButton").onclick = (e) => {
    e.stopPropagation();
    menu.hidden = !menu.hidden;
    $("menuButton").setAttribute("aria-expanded", String(!menu.hidden));
  };
  document.addEventListener("click", (e) => {
    if (menu.hidden || menu.contains(e.target)) return;
    menu.hidden = true;
    $("menuButton").setAttribute("aria-expanded", "false");
  });
  $("wakeToggle").onchange = async (e) => {
    await store.set("keepAwake", e.target.checked);
    keepAwake(e.target.checked);
  };
  $("systemNotifyButton").onclick = async () => {
    menu.hidden = true;
    if (!("Notification" in window)) {
      showHint("這台平板的瀏覽器不支援系統通知。iPad 請先在 Safari 按「分享 → 加入主畫面」，再從主畫面的圖示打開。畫面開著時一樣會跳出通知。");
      return;
    }
    const p = await Notification.requestPermission();
    showHint(p === "granted" ? "系統通知已開啟：切到別的 App 時也會跳通知。" : "沒有開啟系統通知。畫面開著時一樣會跳出通知。");
  };
  $("testSoundButton").onclick = () => {
    menu.hidden = true;
    unlockAudio();
    chime();
  };
  $("leaveButton").onclick = async () => {
    menu.hidden = true;
    if (!confirm("確定要讓這台平板離開診所嗎？這台的紀錄會刪除，之後要再用需要新的配對碼。")) return;
    conn.stop();
    await store.reset();
    location.reload();
  };
}

function showHint(text) {
  const h = $("hint");
  h.textContent = text;
  h.hidden = !text;
}

// ---- 時間線 ----

function wireTimeline() {
  $("timelineDate").value = timelineDay;
  $("timelineDate").max = todayIso();
  $("timelineDate").onchange = (e) => e.target.value && setDay(e.target.value);
  $("prevDay").onclick = () => setDay(addDays(timelineDay, -1));
  $("nextDay").onclick = () => setDay(addDays(timelineDay, 1));
  $("todayButton").onclick = () => setDay(todayIso());
  for (const b of $("sessions").querySelectorAll("button")) {
    b.onclick = () => {
      session = b.dataset.session;
      for (const x of $("sessions").querySelectorAll("button")) x.classList.toggle("on", x === b);
      refresh();
    };
  }
}

function setDay(day) {
  const today = todayIso();
  timelineDay = day > today ? today : day;
  followToday = timelineDay === today;
  $("timelineDate").value = timelineDay;
  $("timelineDate").max = today;
  refresh();
}

async function refresh() {
  renderState();
  const start = parseIsoDate(timelineDay).getTime();
  const end = parseIsoDate(addDays(timelineDay, 1)).getTime();
  const rows = (await store.historyBetween(start, end)).filter((r) => session === "all" || sessionOf(r.at) === session);
  const sent = rows.filter((r) => r.outgoing);
  const received = rows.filter((r) => !r.outgoing);
  const label = session === "all" ? "" : SESSION_TEXT[session];
  $("sentHeader").textContent = `${label}送出 ${sent.length}`;
  $("receivedHeader").textContent = `${label}收到 ${received.length}`;
  renderList($("sentList"), sent);
  renderList($("receivedList"), received);
  $("sentEmpty").hidden = sent.length > 0;
  $("receivedEmpty").hidden = received.length > 0;
  $("nextDay").disabled = $("todayButton").hidden = timelineDay >= todayIso(); // 已經是今天就不用「今天」按鈕
  await loadCards();
  renderRoster();
  renderCompactRecent();
}

// ---- 精簡版（縮小） ----

function applyViewMode() {
  const compact = viewMode === "compact";
  document.body.classList.toggle("compact", compact);
  $("modeButton").textContent = compact ? "放大" : "縮小";
}

/** 精簡版只看今天最近收到的 1 則，一行。 */
async function renderCompactRecent() {
  const today = todayIso();
  const rows = (await store.historyBetween(parseIsoDate(today).getTime(), parseIsoDate(addDays(today, 1)).getTime()))
    .filter((r) => !r.outgoing).slice(0, 1);
  $("compactList").replaceChildren(
    ...rows.map((r) => {
      const n = r.notice;
      const li = el("li");
      li.append(el("b", null, "最近 "), `${n.patientName}　${whenText(n, true)}　${n.senderName} ${hhmm(r.at)}`);
      li.title = [durationText(n.durationMinutes), extraNote(n)].filter(Boolean).join("　");
      return li;
    }),
  );
  $("compactEmpty").hidden = rows.length > 0;
}

function renderList(ul, rows) {
  ul.replaceChildren(
    ...rows.map((r) => {
      const n = r.notice;
      const li = document.createElement("li");
      const body = el("div", "body");
      const title = el("div", "title", n.patientName);
      body.append(title, el("div", null, whenText(n, true)));
      const detail = [r.outgoing ? null : `來自 ${n.senderName}`, durationText(n.durationMinutes), extraNote(n),
        n.recordNo ? "病編 " + n.recordNo : null].filter(Boolean).join("・");
      if (detail) body.append(el("div", "sub", detail));
      li.append(el("div", "time", hhmm(r.at)), body);
      if (r.outgoing) title.append(el("span", "status " + (r.confirmed ? "ok" : "wait"), r.confirmed ? "已送出" : "等待送出"));
      return li;
    }),
  );
}

function el(tag, cls, text) {
  const e = document.createElement(tag);
  if (cls) e.className = cls;
  if (text != null) e.textContent = text;
  return e;
}

// ---- 今天的掛號名單 ----

function todaysPatients() {
  return mergeRosters(rosters.values(), todayIso());
}

/** 名單第二行；讀不到看診時間的人標「掛號」（左邊是第一次看到的時間）。 */
function patientSub(p) {
  return [p.time ? (p.minutes ? `${p.minutes} 分` : null) : "掛號", p.doctor, p.recordNo].filter(Boolean).join("・");
}

function wireRoster() {
  $("doctorFilter").onchange = renderRoster;
  $("rosterSearch").oninput = renderRoster;

  // 姓名欄打字時，從名單找人
  const input = $("patientName");
  const box = $("suggest");
  let active = -1;
  let items = [];
  const close = () => {
    box.hidden = true;
    active = -1;
  };
  const show = () => {
    const q = fold(input.value);
    items = q ? todaysPatients().filter((p) => fold(p.name).includes(q) || fold(p.recordNo).includes(q)).slice(0, 8) : [];
    if (items.length === 0 || (items.length === 1 && items[0].name === input.value.trim())) return close();
    box.replaceChildren(
      ...items.map((p, i) => {
        const li = el("li", i === active ? "active" : "");
        li.append(el("div", "title", p.name), el("div", "sub", [p.recordNo, p.birthday.replace(/-/g, "/"), p.doctor].filter(Boolean).join("・")));
        li.onpointerdown = (ev) => {
          ev.preventDefault();
          pick(p);
          close();
        };
        return li;
      }),
    );
    box.hidden = false;
  };
  input.addEventListener("input", () => {
    active = -1;
    show();
  });
  input.addEventListener("focus", show);
  input.addEventListener("blur", () => setTimeout(close, 150));
  input.addEventListener("keydown", (e) => {
    if (box.hidden) return;
    if (e.key === "ArrowDown" || e.key === "ArrowUp") {
      e.preventDefault();
      active = (active + (e.key === "ArrowDown" ? 1 : -1) + items.length) % items.length;
      show();
    } else if (e.key === "Enter" && active >= 0) {
      e.preventDefault();
      pick(items[active]);
      close();
    } else if (e.key === "Escape") close();
  });
}

/** 從名單選一位病人：帶入姓名和病編。 */
function pick(p) {
  $("patientName").value = p.name;
  if (p.recordNo) $("recordNo").value = p.recordNo;
  setMessage($("formMessage"), "");
  const card = $("noticeForm").closest(".card");
  card.classList.remove("flash");
  void card.offsetWidth;
  card.classList.add("flash");
}

// ---- 名單上的「寫卡」：直接送出，櫃檯會跳「可以寫卡了」 ----

async function loadCards() {
  const today = todayIso();
  const rows = await store.historyBetween(parseIsoDate(today).getTime(), parseIsoDate(addDays(today, 1)).getTime());
  cardsToday = new Set(rows.filter((r) => isCard(r.notice)).map((r) => cardKey(r.notice.patientName, r.notice.recordNo)));
}

function cardButton(p) {
  const key = cardKey(p.name, p.recordNo);
  const done = cardsToday.has(key);
  const b = el("button", done ? "card-button done" : "card-button", done ? "已通知" : "寫卡");
  b.type = "button";
  b.setAttribute("aria-label", done ? `${p.name} 已通知寫卡，再按一次會再通知` : `通知櫃檯可以寫 ${p.name} 的卡`);
  b.onclick = (e) => {
    e.stopPropagation(); // 不要順便把病人帶進表單
    sendCard(p, key);
  };
  return b;
}

async function sendCard(p, key) {
  if (Date.now() - (cardSentAt.get(key) ?? 0) < 5000) return; // 連點只送一次
  cardSentAt.set(key, Date.now());
  try {
    await conn.send(cardNotice(p, config.deviceName));
    showToast(state === "connected" ? `已通知：可以寫 ${p.name} 的卡了` : `已存下 ${p.name} 的寫卡通知，連上後會自動送出`);
  } catch (err) {
    cardSentAt.delete(key);
    showToast(`寫卡通知送出失敗：${err.message}`, true);
  }
  refresh();
}

let toastTimer;

/** 畫面下方短暫出現的一句話；名單可能捲在表單外面，所以不寫在表單裡。 */
function showToast(text, bad = false) {
  const t = $("toast");
  t.textContent = text;
  t.classList.toggle("bad", bad);
  t.hidden = false;
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => (t.hidden = true), bad ? 8000 : 3000);
}

function renderRoster() {
  const isToday = timelineDay === todayIso();
  const all = isToday ? todaysPatients() : [];

  // 醫師選單：保留目前的選擇
  const doctors = [...new Set(all.map((p) => p.doctor).filter(Boolean))].sort();
  const sel = $("doctorFilter");
  const chosen = sel.value;
  const want = ["", ...doctors];
  if ([...sel.options].map((o) => o.value).join("|") !== want.join("|")) {
    sel.replaceChildren(...want.map((d) => new Option(d || "全部醫師", d)));
    sel.value = want.includes(chosen) ? chosen : "";
  }

  const q = fold($("rosterSearch").value);
  const shown = all.filter((p) =>
    (session === "all" || sessionOfMinutes(patientMinutes(p)) === session) &&
    (!sel.value || p.doctor === sel.value) &&
    (!q || fold(p.name).includes(q) || fold(p.recordNo).includes(q)));

  $("rosterHeader").textContent = `${isToday ? (session === "all" ? "今天" : SESSION_TEXT[session]) : ""}名單 ${shown.length}`;
  const sources = [...rosters.values()].filter((r) => r.date === todayIso());
  const latest = Math.max(0, ...sources.map((r) => r.updatedAt));
  $("rosterUpdated").textContent = isToday && sources.length ? `${hhmm(latest)} 更新` : "";
  $("rosterUpdated").title = sources.map((r) => `${r.sender} ${hhmm(r.updatedAt)}`).join("\n");

  $("rosterEmpty").textContent = !isToday ? "掛號名單只有今天的，按「今天」回來"
    : all.length === 0 ? "還沒有名單：診所電腦開著樂晴掛號頁和連動軟體，名單就會自動出現在這裡"
    : shown.length === 0 ? "沒有符合的病人" : "";
  $("rosterEmpty").hidden = !$("rosterEmpty").textContent;

  $("rosterList").replaceChildren(
    ...shown.map((p) => {
      const li = el("li");
      const body = el("div", "body");
      body.append(el("div", "title", p.name), el("div", "sub", patientSub(p)));
      li.append(el("div", "time", p.time || hhmm(p.firstSeen)), body, cardButton(p));
      li.onclick = () => pick(p);
      return li;
    }),
  );
}

// ---- 輸入下次預約 ----

function wireForm() {
  $("nextDate").min = todayIso();
  const pickButton = (text, onclick) => {
    const b = el("button", null, text);
    b.type = "button";
    b.onclick = onclick;
    return b;
  };

  // 下次預約：快捷鍵、選日期、自己填，同一排選一個
  const options = [
    ...AFTER_PICKS.map((a) => [`${a.amountTo ? `${a.amount}-${a.amountTo}` : a.amount}${a.unit === "week" ? "週" : "個月"}`, a]),
    ["選日期", "date"],
    ["自己填", "custom"],
  ];
  $("whenPicks").append(...options.map(([text, value]) => {
    const b = pickButton(text, () => setWhen(value));
    b.pick = value;
    return b;
  }));
  $("afterAmount").oninput = $("afterAmountTo").oninput = $("afterUnit").onchange = updateAfterDate;
  setWhen("date");

  $("durationPicks").prepend(...DURATION_PICKS.map((m) => {
    const b = pickButton(m === 60 ? "1小時" : `${m}分`, () => {
      $("duration").value = Number($("duration").value) === m ? "" : m;
      markPicks();
    });
    b.pick = m;
    return b;
  }));
  $("notePicks").append(...NOTE_PICKS.map((phrase) => {
    const b = pickButton(phrase, () => {
      $("note").value = toggleNote($("note").value, phrase);
      markPicks();
    });
    b.pick = phrase;
    return b;
  }));
  $("duration").oninput = $("note").oninput = markPicks;

  $("noticeForm").onsubmit = async (e) => {
    e.preventDefault();
    const msg = $("formMessage");
    const today = todayIso();
    let nextDate;
    let after = null;
    if (when === "date") {
      nextDate = $("nextDate").value;
      if (!nextDate) return setMessage(msg, "請選下次預約日期", "error");
      if (nextDate < today) return setMessage(msg, "下次預約日期已經過了，請重選", "error");
    } else {
      after = currentAfter();
      if (!after) return setMessage(msg, "請填幾週或幾個月後，例如 4 到 6 週", "error");
      nextDate = afterFrom(today, after);
    }
    const duration = $("duration").value;
    const notice = {
      patientName: $("patientName").value.trim(),
      recordNo: blank($("recordNo").value),
      nextDate,
      nextDateTo: after && afterLast(today, after),
      after,
      durationMinutes: duration ? Number(duration) : null,
      note: blank($("note").value),
      senderName: config.deviceName,
      createdAt: localIsoTimestamp(),
    };
    $("sendButton").disabled = true;
    try {
      await conn.send(notice);
      $("patientName").value = $("recordNo").value = $("note").value = $("duration").value = "";
      markPicks();
      setMessage(msg, state === "connected" ? `已送出：${notice.patientName}` : "目前離線，已存起來，連上後會自動送出", state === "connected" ? "ok" : "error");
      if (!followToday) setDay(todayIso());
    } catch (err) {
      setMessage(msg, err.message, "error");
    } finally {
      $("sendButton").disabled = false;
      refresh();
    }
  };
}

function setWhen(value) {
  when = value;
  $("nextDate").hidden = when !== "date";
  $("afterPanel").hidden = when !== "custom";
  $("afterDate").hidden = when === "date";
  updateAfterDate();
  markPicks();
}

/** 目前選的「幾週／幾個月後」；選日期、或自己填的數字不對時回 null。 */
function currentAfter() {
  if (when === "date") return null;
  if (when !== "custom") return when;
  const unit = $("afterUnit").value;
  const max = maxAfter(unit);
  const amount = Number($("afterAmount").value);
  const to = $("afterAmountTo").value === "" ? null : Number($("afterAmountTo").value);
  const ok = (n) => Number.isInteger(n) && n >= 1 && n <= max;
  if (!ok(amount) || (to !== null && (!ok(to) || to < amount))) return null;
  return to !== null && to > amount ? { amount, amountTo: to, unit } : { amount, unit };
}

function updateAfterDate() {
  const after = currentAfter();
  const today = todayIso();
  const last = after && afterLast(today, after);
  $("afterDate").textContent = after ? dateText(afterFrom(today, after)) + (last ? " ～ " + dateText(last) : "") : "";
}

/** 選到的快捷鍵標起來。 */
function markPicks() {
  const mark = (id, on) => {
    for (const b of $(id).querySelectorAll("button")) {
      b.classList.toggle("on", on(b.pick));
      b.setAttribute("aria-pressed", String(on(b.pick)));
    }
  };
  mark("whenPicks", (v) => v === when);
  mark("durationPicks", (m) => Number($("duration").value) === m);
  mark("notePicks", (p) => hasNote($("note").value, p));
}

function blank(s) {
  const t = s.trim();
  return t ? t : null;
}

function setMessage(elm, text, kind = "") {
  elm.textContent = text;
  elm.classList.remove("ok", "error", "info", "warn");
  if (kind) elm.classList.add(kind);
}

// ---------------------------------------------------------------------------
// 收到通知：跳出來、發聲音；切到別的 App 時改用系統通知

const popupQueue = [];

async function onNotice({ id, notice, at }) {
  if (!(await store.popupEnabled())) return;
  popupQueue.push({ notice, at });
  if (popupQueue.length === 1) showPopup();
  else showPopupMore(); // 已經有一則跳出來了，只更新「後面還有幾則」
  chime();
  if (navigator.vibrate) navigator.vibrate([200, 100, 200]);
  if (document.visibilityState !== "visible" && "Notification" in window && Notification.permission === "granted") {
    const reg = await navigator.serviceWorker?.getRegistration();
    const title = `${notice.patientName}　${isCard(notice) ? "" : "下次 "}${whenText(notice, true)}`;
    const body = `來自 ${notice.senderName}` + (extraNote(notice) ? "：" + extraNote(notice) : "");
    if (reg) reg.showNotification(title, { body, tag: id, icon: "/icon-192.png" }).catch(() => {});
  }
}

function showPopupMore() {
  $("popupMore").textContent = popupQueue.length > 1 ? `後面還有 ${popupQueue.length - 1} 則` : "";
}

function showPopup() {
  const item = popupQueue[0];
  if (!item) {
    $("popup").hidden = true;
    return;
  }
  const n = item.notice;
  $("popupHeader").textContent = `${n.senderName}・${hhmm(Date.parse(n.createdAt) || item.at)}`;
  $("popupPatient").textContent = n.patientName;
  $("popupWhen").textContent = whenText(n);
  $("popupWhen").classList.toggle("card-ready", isCard(n));
  $("popupDetail").textContent = [durationText(n.durationMinutes), extraNote(n), n.recordNo ? "病編 " + n.recordNo : null].filter(Boolean).join("・");
  showPopupMore();
  $("popup").hidden = false;
  $("popupOk").onclick = () => {
    popupQueue.shift();
    showPopup();
  };
  $("popupOk").focus();
}

// ---- 提示音：平板要先點過一次畫面才能發聲 ----

let audio;
const AUDIO_HINT = "收到通知了，但這台還不能發出提示音：點一下畫面任何地方就會開啟。";

function wireAudioUnlock() {
  const once = () => {
    unlockAudio();
    document.removeEventListener("pointerdown", once);
    document.removeEventListener("keydown", once);
  };
  document.addEventListener("pointerdown", once);
  document.addEventListener("keydown", once);
}

function unlockAudio() {
  try {
    if (!audio) audio = new (window.AudioContext || window.webkitAudioContext)();
    if (audio.state === "suspended") audio.resume();
  } catch {
    // 沒有聲音也沒關係，畫面一樣會跳
  }
}

function chime() {
  if (!audio || audio.state !== "running") {
    showHint(AUDIO_HINT);
    return;
  }
  const t = audio.currentTime;
  for (const [i, f] of [880, 1318.5].entries()) {
    const o = audio.createOscillator();
    const g = audio.createGain();
    o.type = "sine";
    o.frequency.value = f;
    g.gain.setValueAtTime(0.0001, t + i * 0.22);
    g.gain.exponentialRampToValueAtTime(0.4, t + i * 0.22 + 0.02);
    g.gain.exponentialRampToValueAtTime(0.0001, t + i * 0.22 + 0.5);
    o.connect(g).connect(audio.destination);
    o.start(t + i * 0.22);
    o.stop(t + i * 0.22 + 0.55);
  }
  if ($("hint").textContent === AUDIO_HINT) showHint("");
}

// ---- 螢幕保持常亮（放在櫃檯的平板用） ----

let wakeLock = null;

async function keepAwake(on) {
  if (!on) {
    await wakeLock?.release().catch(() => {});
    wakeLock = null;
    return;
  }
  if (!("wakeLock" in navigator)) {
    showHint("這台平板的瀏覽器不支援「螢幕保持常亮」，請到平板的設定把自動鎖定關掉。");
    return;
  }
  try {
    wakeLock = await navigator.wakeLock.request("screen");
  } catch {
    // 畫面不在前景時會失敗；回到畫面時再試
  }
}

document.addEventListener("visibilitychange", () => {
  if (document.visibilityState === "visible" && $("wakeToggle")?.checked) keepAwake(true);
  if (document.visibilityState === "visible" && config) {
    if (followToday && timelineDay !== todayIso()) setDay(todayIso());
    else refresh();
  }
});
