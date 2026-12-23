// 網頁版的核心邏輯：配對碼、加解密、通知格式、日期。
// 和電腦端（client/src/SyncForMoen.Core）完全相同的格式，兩邊互通。
// 這個檔案不碰畫面也不碰儲存，Node 也能直接測試。

const enc = new TextEncoder();
const dec = new TextDecoder();

// ---------------------------------------------------------------------------
// 配對碼（同 Pairing.cs）

export const ALPHABET = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
export const CODE_LENGTH = 8;
export const PBKDF2_ITERATIONS = 200_000;
const LOOKUP_SALT = enc.encode("syncformoen-lookup-v1");
const WRAP_AAD = enc.encode("syncformoen-pairing-v1");

/** 把使用者打的碼整理成 ABCD-EF23；不合法回 null。小寫、空白、全形都接受。 */
export function normalizeCode(input) {
  if (typeof input !== "string") return null;
  let out = "";
  for (const raw of input.normalize("NFKC")) {
    if (raw === "-" || raw === " " || raw === "\t") continue;
    const c = raw.toUpperCase();
    if (c.length !== 1 || !ALPHABET.includes(c)) return null;
    out += c;
  }
  return out.length === CODE_LENGTH ? `${out.slice(0, 4)}-${out.slice(4)}` : null;
}

function canonical(code) {
  const n = normalizeCode(code);
  if (!n) throw new Error("invalid pairing code");
  return n.replace("-", "");
}

async function pbkdf2(code, salt, iterations = PBKDF2_ITERATIONS) {
  const base = await crypto.subtle.importKey("raw", enc.encode(canonical(code)), "PBKDF2", false, ["deriveBits"]);
  return new Uint8Array(await crypto.subtle.deriveBits({ name: "PBKDF2", hash: "SHA-256", salt, iterations }, base, 256));
}

export async function lookupId(code, iterations) {
  return toHex(await pbkdf2(code, LOOKUP_SALT, iterations));
}

/** 用配對碼解開診所金鑰，回傳不可匯出的 AES-GCM 金鑰。配對碼不對會丟錯。 */
export async function unwrapClinicKey(code, saltB64, wrappedB64, iterations) {
  const kekBytes = await pbkdf2(code, fromBase64(saltB64), iterations);
  const kek = await crypto.subtle.importKey("raw", kekBytes, "AES-GCM", false, ["decrypt"]);
  const input = fromBase64(wrappedB64);
  if (input.length !== 12 + 32 + 16) throw new Error("bad wrapped key");
  const raw = new Uint8Array(
    await crypto.subtle.decrypt({ name: "AES-GCM", iv: input.slice(0, 12), additionalData: WRAP_AAD, tagLength: 128 }, kek, input.slice(12)),
  );
  try {
    return await importClinicKey(raw);
  } finally {
    raw.fill(0);
  }
}

export function importClinicKey(raw, extractable = false) {
  return crypto.subtle.importKey("raw", raw, "AES-GCM", extractable, ["encrypt", "decrypt"]);
}

// ---------------------------------------------------------------------------
// 通知加解密（同 ClinicCrypto.cs）：base64(nonce 12 | 密文 | tag 16)，附加資料綁定診所與種類

export const KIND_APPT = "appt";

function aad(clinicId, kind) {
  return enc.encode(`syncformoen-v1|${clinicId}|${kind}`);
}

export async function encryptBody(key, clinicId, kind, plainBytes) {
  const nonce = crypto.getRandomValues(new Uint8Array(12));
  const ct = new Uint8Array(await crypto.subtle.encrypt({ name: "AES-GCM", iv: nonce, additionalData: aad(clinicId, kind), tagLength: 128 }, key, plainBytes));
  const out = new Uint8Array(12 + ct.length);
  out.set(nonce, 0);
  out.set(ct, 12);
  return toBase64(out);
}

export async function decryptBody(key, clinicId, kind, body) {
  const input = fromBase64(body);
  if (input.length < 28) throw new Error("too short");
  return new Uint8Array(
    await crypto.subtle.decrypt({ name: "AES-GCM", iv: input.slice(0, 12), additionalData: aad(clinicId, kind), tagLength: 128 }, key, input.slice(12)),
  );
}

// ---------------------------------------------------------------------------
// 通知內容（同 AppointmentNotice.cs，JSON 欄位用 camelCase）

export const MAX_NAME = 50;
export const MAX_NOTE = 500;
export const MAX_DURATION = 480;
export const maxAfter = (unit) => (unit === "week" ? 104 : 36);

/** 名單上按「寫卡」的通知：type 是 "card"，種類一樣是 appt，舊版電腦會照一般通知跳出來。 */
export const TYPE_CARD = "card";
export const CARD_TEXT = "可以寫卡了";
export const isCard = (n) => n.type === TYPE_CARD;

export function cardNotice(patient, senderName, now = new Date()) {
  return {
    type: TYPE_CARD,
    patientName: patient.name,
    recordNo: patient.recordNo || null,
    nextDate: isoDate(now), // 必填欄位，給舊版看的；新版不顯示
    note: CARD_TEXT,
    senderName,
    createdAt: localIsoTimestamp(now),
  };
}

/** 畫面上要另外顯示的內容；寫卡通知的內容已經在 whenText 裡，不重複。 */
export const extraNote = (n) => (isCard(n) ? null : n.note);

/** 今天通知過寫卡的病人：有病編就認病編，沒有才認姓名（同 CardNotices.cs）。 */
export const cardKey = (name, recordNo) => (recordNo ? "no:" + fold(recordNo) : "name:" + fold(name));

/** 回傳錯誤訊息（中文），沒問題回 null。 */
export function validateNotice(n) {
  if (!n.patientName || !n.patientName.trim()) return "請填病人姓名";
  if (n.patientName.trim().length > MAX_NAME) return `姓名最多 ${MAX_NAME} 字`;
  if (n.recordNo && n.recordNo.length > 20) return "病編最多 20 字";
  if (!/^\d{4}-\d{2}-\d{2}$/.test(n.nextDate ?? "")) return "請選下次預約日期";
  if (n.after) {
    const max = maxAfter(n.after.unit);
    if (!Number.isInteger(n.after.amount) || n.after.amount < 1 || n.after.amount > max)
      return `${n.after.unit === "week" ? "週" : "月"}數要在 1 到 ${max} 之間`;
    if (n.after.amountTo != null && (!Number.isInteger(n.after.amountTo) || n.after.amountTo <= n.after.amount || n.after.amountTo > max))
      return "區段後面的數字要比前面大，例如 4 到 6 週";
  }
  if (n.durationMinutes != null && (n.durationMinutes < 1 || n.durationMinutes > MAX_DURATION)) return "時長要在 1 分鐘到 8 小時之間";
  if (n.note && n.note.length > MAX_NOTE) return `內容最多 ${MAX_NOTE} 字`;
  return null;
}

/** 去掉空的欄位，和電腦端一樣（空值不寫進 JSON）。 */
export function noticeToBytes(n) {
  const o = {};
  for (const k of ["type", "patientName", "recordNo", "nextDate", "nextDateTo", "after", "durationMinutes", "note", "senderName", "createdAt"]) {
    if (n[k] !== undefined && n[k] !== null && n[k] !== "") o[k] = n[k];
  }
  return enc.encode(JSON.stringify(o));
}

/** 讀電腦端送來的 JSON。欄位名稱不分大小寫（.NET 的 Web 預設也是）。 */
export function noticeFromBytes(bytes) {
  const raw = JSON.parse(dec.decode(bytes));
  if (typeof raw !== "object" || raw === null) throw new Error("bad notice");
  const lower = {};
  for (const [k, v] of Object.entries(raw)) lower[k.toLowerCase()] = v;
  const n = {
    patientName: String(lower.patientname ?? ""),
    recordNo: lower.recordno ?? null,
    nextDate: String(lower.nextdate ?? ""),
    after: null,
    durationMinutes: lower.durationminutes ?? null,
    note: lower.note ?? null,
    senderName: String(lower.sendername ?? ""),
    createdAt: String(lower.createdat ?? ""),
  };
  if (lower.type != null) n.type = String(lower.type);
  if (lower.after && typeof lower.after === "object") {
    const a = {};
    for (const [k, v] of Object.entries(lower.after)) a[k.toLowerCase()] = v;
    n.after = { amount: Number(a.amount), unit: String(a.unit).toLowerCase() === "month" ? "month" : "week" };
    // 電腦端 1.2.0 起可以給區段，例如 4-6 週後（amountTo = 6，nextDateTo = 最晚那天）。
    if (Number(a.amountto) > n.after.amount) n.after.amountTo = Number(a.amountto);
  }
  if (/^\d{4}-\d{2}-\d{2}$/.test(lower.nextdateto ?? "") && lower.nextdateto > n.nextDate) n.nextDateTo = lower.nextdateto;
  if (!n.patientName || !n.nextDate || !n.senderName) throw new Error("missing fields");
  return n;
}

// ---------------------------------------------------------------------------
// 掛號名單（同 Roster.cs 的 SharedRoster）：電腦端讀到樂晴名單後加密分享，種類 "roster"

export const KIND_ROSTER = "roster";

/** 讀電腦端分享的名單；格式不對回 null。 */
export function rosterFromBytes(bytes) {
  let raw;
  try {
    raw = JSON.parse(dec.decode(bytes));
  } catch {
    return null;
  }
  if (!raw || raw.v !== 1 || !/^\d{4}-\d{2}-\d{2}$/.test(raw.date) || !Array.isArray(raw.rows)) return null;
  const updatedAt = Number(raw.updatedAt) || Date.now();
  const str = (v) => (typeof v === "string" ? v.trim().slice(0, 100) : "");
  const patients = [];
  for (const r of raw.rows.slice(0, 500)) {
    if (!r || typeof r !== "object") continue;
    const name = str(r.name);
    if (!name) continue;
    const time = /^\d{2}:\d{2}$/.test(str(r.time)) ? str(r.time) : "";
    const minutes = Number.isInteger(r.minutes) && r.minutes > 0 && r.minutes <= 600 ? r.minutes : null;
    patients.push({ name, recordNo: str(r.no), birthday: str(r.birthday), doctor: str(r.doctor), time, minutes, firstSeen: Number(r.firstSeen) || updatedAt });
  }
  return { date: raw.date, sender: str(raw.sender) || "其他電腦", updatedAt, patients };
}

/** 全形轉半形、臺→台、大寫，用來比對姓名和病編。 */
export function fold(s) {
  return String(s ?? "").trim().normalize("NFKC").replace(/臺/g, "台").toUpperCase();
}

function patientKey(p) {
  return p.recordNo ? "no:" + fold(p.recordNo) : "nb:" + fold(p.name) + "|" + p.birthday;
}

/** 看診時間（分鐘，從 0 點起算）；沒有就用第一次看到的時間。 */
export function patientMinutes(p) {
  if (p.time) {
    const [h, m] = p.time.split(":").map(Number);
    return h * 60 + m;
  }
  const d = new Date(p.firstSeen);
  return d.getHours() * 60 + d.getMinutes();
}

export function sessionOfMinutes(min) {
  return min < 13 * 60 ? "morning" : min < 18 * 60 ? "afternoon" : "evening";
}

/** 把各台電腦今天的名單合在一起：新的在前、同一位病人只列一次，依看診時間排。 */
export function mergeRosters(rosters, today) {
  const seen = new Set();
  const out = [];
  for (const r of [...rosters].filter((x) => x.date === today).sort((a, b) => b.updatedAt - a.updatedAt)) {
    for (const p of r.patients) {
      const k = patientKey(p);
      if (seen.has(k)) continue;
      seen.add(k);
      out.push(p);
    }
  }
  return out.map((p, i) => ({ p, i, m: patientMinutes(p) })).sort((a, b) => a.m - b.m || a.i - b.i).map((x) => x.p);
}

// ---------------------------------------------------------------------------
// 日期（本機時間）

const WEEKDAYS = ["日", "一", "二", "三", "四", "五", "六"];

export function isoDate(d) {
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, "0")}-${String(d.getDate()).padStart(2, "0")}`;
}

export function parseIsoDate(s) {
  const [y, m, d] = s.split("-").map(Number);
  return new Date(y, m - 1, d);
}

export function todayIso(now = new Date()) {
  return isoDate(now);
}

export function addDays(iso, days) {
  const d = parseIsoDate(iso);
  d.setDate(d.getDate() + days);
  return isoDate(d);
}

/** 加幾個月；月底超出時停在那個月最後一天（和 .NET 的 AddMonths 一樣）。 */
export function addMonths(iso, months) {
  const [y, m, d] = iso.split("-").map(Number);
  const total = y * 12 + (m - 1) + months;
  const ny = Math.floor(total / 12);
  const nm = total % 12;
  const last = new Date(ny, nm + 1, 0).getDate();
  return isoDate(new Date(ny, nm, Math.min(d, last)));
}

export function afterFrom(startIso, after) {
  return after.unit === "week" ? addDays(startIso, 7 * after.amount) : addMonths(startIso, after.amount);
}

/** 區段最晚的那天；不是區段回 null。 */
export function afterLast(startIso, after) {
  return after.amountTo > after.amount ? afterFrom(startIso, { ...after, amount: after.amountTo }) : null;
}

/** 表單上的快捷鍵（和電腦端 QuickPicks.cs 的預設一樣）。 */
export const AFTER_PICKS = [
  { amount: 1, amountTo: 4, unit: "week" },
  { amount: 4, amountTo: 6, unit: "week" },
  { amount: 3, unit: "month" },
  { amount: 6, unit: "month" },
];
export const DURATION_PICKS = [15, 30, 60];
export const NOTE_PICKS = ["洗牙", "拆線", "看報告", "補牙", "根管治療", "回診"];

const noteParts = (text) => text.split("、").map((s) => s.trim()).filter(Boolean);

export function hasNote(text, phrase) {
  return noteParts(text).includes(phrase);
}

/** 按內容快捷詞：還沒有就加在後面（用「、」隔開），已經有就拿掉。 */
export function toggleNote(text, phrase) {
  const parts = noteParts(text);
  if (parts.includes(phrase)) return parts.filter((p) => p !== phrase).join("、");
  const t = text.trim();
  return t ? `${t}、${phrase}` : phrase;
}

export function afterText(after) {
  const span = after.amountTo > after.amount ? `${after.amount}-${after.amountTo}` : `${after.amount}`;
  return after.unit === "week" ? `${span} 週後` : `${span} 個月後`;
}

/** 「2027/3/19（五）」；short 時省略年份。 */
export function dateText(iso, short = false) {
  const d = parseIsoDate(iso);
  const md = `${d.getMonth() + 1}/${d.getDate()}（${WEEKDAYS[d.getDay()]}）`;
  return short ? md : `${d.getFullYear()}/${md}`;
}

export function whenText(n, short = false) {
  if (isCard(n)) return CARD_TEXT;
  const date = dateText(n.nextDate, short) + (n.nextDateTo ? "～" + dateText(n.nextDateTo, short) : "");
  return n.after ? `${afterText(n.after)}・${date}` : date;
}

export function durationText(minutes) {
  if (minutes == null) return null;
  const h = Math.floor(minutes / 60);
  const m = minutes % 60;
  if (h === 0) return `${m} 分鐘`;
  if (m === 0) return `${h} 小時`;
  return `${h} 小時 ${m} 分`;
}

export function hhmm(ms) {
  const d = new Date(ms);
  return `${String(d.getHours()).padStart(2, "0")}:${String(d.getMinutes()).padStart(2, "0")}`;
}

/** 診次：午診從 13:00、晚診從 18:00 開始（同 ClinicSession.cs）。 */
export function sessionOf(ms) {
  const d = new Date(ms);
  const minutes = d.getHours() * 60 + d.getMinutes();
  return minutes < 13 * 60 ? "morning" : minutes < 18 * 60 ? "afternoon" : "evening";
}

export const SESSION_TEXT = { morning: "早診", afternoon: "午診", evening: "晚診" };

/** ISO 時間加上本機時區，例如 2026-12-21T21:05:00.000+08:00（電腦端讀得懂）。 */
export function localIsoTimestamp(d = new Date()) {
  const off = -d.getTimezoneOffset();
  const sign = off >= 0 ? "+" : "-";
  const abs = Math.abs(off);
  const pad = (x, n = 2) => String(x).padStart(n, "0");
  return `${isoDate(d)}T${pad(d.getHours())}:${pad(d.getMinutes())}:${pad(d.getSeconds())}.${pad(d.getMilliseconds(), 3)}${sign}${pad(Math.floor(abs / 60))}:${pad(abs % 60)}`;
}

// ---------------------------------------------------------------------------

export function toHex(b) {
  return Array.from(b, (x) => x.toString(16).padStart(2, "0")).join("");
}

export function toBase64(b) {
  let s = "";
  for (let i = 0; i < b.length; i += 0x8000) s += String.fromCharCode(...b.subarray(i, i + 0x8000));
  return btoa(s);
}

export function fromBase64(s) {
  const t = String(s).replace(/-/g, "+").replace(/_/g, "/");
  const bin = atob(t + "===".slice((t.length + 3) % 4));
  const out = new Uint8Array(bin.length);
  for (let i = 0; i < bin.length; i++) out[i] = bin.charCodeAt(i);
  return out;
}
