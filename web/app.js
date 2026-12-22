// 網頁版（平板用）畫面。功能和電腦端主視窗一樣：送出下次預約通知、收到時跳出來、
// 依日期和診次看送出／收到紀錄，旁邊是診所電腦即時分享過來的今天掛號名單（只放記憶體）。

import {
  SESSION_TEXT, addDays, afterFrom, dateText, durationText, fold, hhmm, localIsoTimestamp, lookupId,
  maxAfter, mergeRosters, normalizeCode, parseIsoDate, patientMinutes, sessionOf, sessionOfMinutes,
  todayIso, unwrapClinicKey, whenText,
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
let whenMode = "date";
const rosters = new Map(); // 裝置 id → 那台電腦最新的名單
let viewMode = "auto"; // auto：視窗窄（Slide Over、小視窗）時自動用精簡版；compact／full：使用者自己選的
const COMPACT_WIDTH = 560;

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
  $("deviceLabel").textContent = "這台平板：" + config.deviceName;
  $("popupToggle").checked = await store.popupEnabled();
  $("wakeToggle").checked = (await store.get("keepAwake")) === true;

  viewMode = (await store.get("viewMode")) ?? "auto";
  applyViewMode();
  window.addEventListener("resize", applyViewMode);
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
    if (e.target.checked) unlockAudio();
  };
  const menu = $("menu");
  $("menuButton").onclick = (e) => {
    e.stopPropagation();
    menu.hidden = !menu.hidden;
    $("menuButton").setAttribute("aria-expanded", String(!menu.hidden));
  };
  document.addEventListener("click", (e) => {
    if (!menu.hidden && !menu.contains(e.target)) menu.hidden = true;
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
  $("sentHeader").textContent = `${label}送出（${sent.length}）`;
  $("receivedHeader").textContent = `${label}收到（${received.length}）`;
  renderList($("sentList"), sent);
  renderList($("receivedList"), received);
  $("sentEmpty").hidden = sent.length > 0;
  $("receivedEmpty").hidden = received.length > 0;
  $("nextDay").disabled = timelineDay >= todayIso();
  renderRoster();
  renderCompactRecent();
}

// ---- 精簡版（縮小） ----

function applyViewMode() {
  const compact = viewMode === "compact" || (viewMode === "auto" && window.innerWidth <= COMPACT_WIDTH);
  document.body.classList.toggle("compact", compact);
  // 精簡版沒有欄位名稱，選單第一項直接寫「時長」、內容欄寫「內容」
  $("duration").options[0].textContent = compact ? "時長" : "不指定";
  const [dateBtn, afterBtn] = $("whenMode").querySelectorAll("button");
  dateBtn.textContent = compact ? "日期" : "指定日期";
  afterBtn.textContent = compact ? "幾週後" : "幾週／幾個月後";
  $("note").placeholder = compact ? "內容（選填）" : "例如：洗牙、拆線、看報告";
  $("patientName").placeholder = compact ? "病人姓名（打字找名單）" : "打字搜尋今天的掛號名單（姓名或病編）";
  $("modeButton").textContent = compact ? "完整版" : "縮小";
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
      li.append(el("b", null, "最近 "), `${n.patientName}　下次 ${whenText(n, true)}　${n.senderName} ${hhmm(r.at)}`);
      li.title = [durationText(n.durationMinutes), n.note].filter(Boolean).join("　");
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
      body.append(el("div", "title", `${n.patientName}　下次 ${whenText(n, true)}`));
      const detail = [durationText(n.durationMinutes), n.note, n.recordNo ? "病編 " + n.recordNo : null,
        (r.outgoing ? "" : `來自 ${n.senderName} `) + hhmm(r.at)].filter(Boolean).join("　");
      body.append(el("div", "detail", detail));
      li.append(body);
      if (r.outgoing) li.append(el("div", "status " + (r.confirmed ? "ok" : "wait"), r.confirmed ? "已送出" : "等待送出"));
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

function patientSub(p, withTime = true) {
  const time = p.time ? p.time + (p.minutes ? `（${p.minutes} 分）` : "") : hhmm(p.firstSeen) + " 掛號";
  return [withTime ? time : null, p.doctor, p.recordNo].filter(Boolean).join("　");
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
        li.append(el("div", "name", p.name), el("div", "sub", [p.recordNo, p.birthday.replace(/-/g, "/"), p.doctor].filter(Boolean).join("　")));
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

  $("rosterHeader").textContent = `${isToday ? (session === "all" ? "今天" : SESSION_TEXT[session]) : ""}名單（${shown.length}）`;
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
      li.append(el("div", "name", p.name), el("div", "sub", patientSub(p)));
      li.onclick = () => pick(p);
      return li;
    }),
  );
}

// ---- 輸入下次預約 ----

function wireForm() {
  $("nextDate").min = todayIso();
  for (const b of $("whenMode").querySelectorAll("button")) {
    b.onclick = () => {
      whenMode = b.dataset.mode;
      for (const x of $("whenMode").querySelectorAll("button")) x.classList.toggle("on", x === b);
      $("nextDate").hidden = whenMode !== "date";
      $("afterPanel").hidden = whenMode !== "after";
      updateAfterDate();
    };
  }
  const amount = $("afterAmount");
  const clamp = () => {
    const max = maxAfter($("afterUnit").value);
    amount.max = String(max);
    const v = Math.round(Number(amount.value));
    amount.value = String(Number.isFinite(v) ? Math.min(max, Math.max(1, v)) : 1);
    updateAfterDate();
  };
  $("afterMinus").onclick = () => { amount.value = String(Number(amount.value) - 1); clamp(); };
  $("afterPlus").onclick = () => { amount.value = String(Number(amount.value) + 1); clamp(); };
  amount.onchange = clamp;
  amount.oninput = updateAfterDate;
  $("afterUnit").onchange = clamp;

  $("noticeForm").onsubmit = async (e) => {
    e.preventDefault();
    const msg = $("formMessage");
    const today = todayIso();
    let nextDate;
    let after = null;
    if (whenMode === "date") {
      nextDate = $("nextDate").value;
      if (!nextDate) return setMessage(msg, "請選下次預約日期", "error");
    } else {
      after = { amount: Math.round(Number($("afterAmount").value)), unit: $("afterUnit").value };
      nextDate = afterFrom(today, after);
    }
    const duration = $("duration").value;
    const notice = {
      patientName: $("patientName").value.trim(),
      recordNo: blank($("recordNo").value),
      nextDate,
      after,
      durationMinutes: duration ? Number(duration) : null,
      note: blank($("note").value),
      senderName: config.deviceName,
      createdAt: localIsoTimestamp(),
    };
    $("sendButton").disabled = true;
    try {
      await conn.send(notice);
      $("patientName").value = $("recordNo").value = $("note").value = "";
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

function updateAfterDate() {
  const amount = Math.round(Number($("afterAmount").value));
  const unit = $("afterUnit").value;
  $("afterDate").textContent = amount >= 1 && amount <= maxAfter(unit) ? `（${dateText(afterFrom(todayIso(), { amount, unit }))}）` : "";
}

function blank(s) {
  const t = s.trim();
  return t ? t : null;
}

function setMessage(elm, text, kind = "") {
  elm.textContent = text;
  elm.className = "message" + (kind ? " " + kind : "") + (elm.classList.contains("grow2") ? " grow2" : "");
}

// ---------------------------------------------------------------------------
// 收到通知：跳出來、發聲音；切到別的 App 時改用系統通知

const popupQueue = [];

async function onNotice({ id, notice, at }) {
  if (!(await store.popupEnabled())) return;
  popupQueue.push({ notice, at });
  if (popupQueue.length === 1) showPopup();
  chime();
  if (navigator.vibrate) navigator.vibrate([200, 100, 200]);
  if (document.visibilityState !== "visible" && "Notification" in window && Notification.permission === "granted") {
    const reg = await navigator.serviceWorker?.getRegistration();
    const title = `${notice.patientName}　下次 ${whenText(notice, true)}`;
    const body = `來自 ${notice.senderName}` + (notice.note ? "：" + notice.note : "");
    if (reg) reg.showNotification(title, { body, tag: id, icon: "/icon-192.png" }).catch(() => {});
  }
}

function showPopup() {
  const item = popupQueue[0];
  if (!item) {
    $("popup").hidden = true;
    return;
  }
  const n = item.notice;
  $("popupHeader").textContent = `來自 ${n.senderName}・${hhmm(Date.parse(n.createdAt) || item.at)}`;
  $("popupPatient").textContent = n.patientName + (n.recordNo ? `（${n.recordNo}）` : "");
  $("popupWhen").textContent = "下次預約 " + whenText(n);
  $("popupDetail").textContent = [n.durationMinutes ? "時長 " + durationText(n.durationMinutes) : null, n.note].filter(Boolean).join("　");
  $("popupMore").textContent = popupQueue.length > 1 ? `還有 ${popupQueue.length - 1} 則` : "";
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
