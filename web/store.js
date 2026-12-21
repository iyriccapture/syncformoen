// 平板本機儲存（IndexedDB），同電腦端的 LocalStore：
//   kv       設定、最後收到的流水號、要不要跳通知
//   outbox   待送匣：送出前先存，斷網、關掉分頁都不會丟
//   history  一年內送出和收到的紀錄
// 診所金鑰存成「不可匯出」的 CryptoKey：網頁程式能拿來加解密，但讀不出金鑰本身。

const DB_NAME = "syncformoen";
const DB_VERSION = 1;
export const HISTORY_RETENTION_MS = 365 * 24 * 60 * 60 * 1000;

function req(r) {
  return new Promise((resolve, reject) => {
    r.onsuccess = () => resolve(r.result);
    r.onerror = () => reject(r.error);
  });
}

function done(tx) {
  return new Promise((resolve, reject) => {
    tx.oncomplete = () => resolve();
    tx.onerror = () => reject(tx.error);
    tx.onabort = () => reject(tx.error ?? new Error("aborted"));
  });
}

export class Store {
  static async open() {
    const open = indexedDB.open(DB_NAME, DB_VERSION);
    open.onupgradeneeded = () => {
      const db = open.result;
      if (!db.objectStoreNames.contains("kv")) db.createObjectStore("kv");
      if (!db.objectStoreNames.contains("outbox")) db.createObjectStore("outbox", { keyPath: "id" });
      if (!db.objectStoreNames.contains("history")) {
        const h = db.createObjectStore("history", { keyPath: "id" });
        h.createIndex("at", "at");
      }
    };
    const db = await req(open);
    const store = new Store(db);
    store.lastSeq = Number((await store.get("lastSeq")) ?? 0);
    return store;
  }

  constructor(db) {
    this.db = db;
    this.lastSeq = 0;
  }

  async get(k) {
    return req(this.db.transaction("kv").objectStore("kv").get(k));
  }

  async set(k, v) {
    const tx = this.db.transaction("kv", "readwrite");
    tx.objectStore("kv").put(v, k);
    await done(tx);
  }

  /** 這台的設定：{ relayUrl, clinicId, deviceId, token, deviceName, key(CryptoKey) }，沒加入過回 undefined。 */
  config() {
    return this.get("config");
  }

  async saveConfig(config, latestSeq) {
    const tx = this.db.transaction(["kv", "outbox", "history"], "readwrite");
    const kv = tx.objectStore("kv");
    kv.put(config, "config");
    kv.put(latestSeq, "lastSeq");
    tx.objectStore("outbox").clear();
    tx.objectStore("history").clear();
    await done(tx);
    this.lastSeq = latestSeq;
  }

  /** 離開診所：清掉這台的所有資料。 */
  async reset() {
    const tx = this.db.transaction(["kv", "outbox", "history"], "readwrite");
    for (const s of ["kv", "outbox", "history"]) tx.objectStore(s).clear();
    await done(tx);
    this.lastSeq = 0;
  }

  async popupEnabled() {
    return (await this.get("popupEnabled")) !== false;
  }

  /** 送出前：同時寫進待送匣和「送出」紀錄。 */
  async enqueue(item) {
    const tx = this.db.transaction(["outbox", "history"], "readwrite");
    tx.objectStore("outbox").put({ id: item.id, kind: item.kind, body: item.body, createdAt: item.createdAt });
    tx.objectStore("history").put({ id: item.id, seq: null, outgoing: true, notice: item.notice, at: item.createdAt, confirmed: false });
    await done(tx);
  }

  async pendingOutbox() {
    const all = await req(this.db.transaction("outbox").objectStore("outbox").getAll());
    return all.sort((a, b) => a.createdAt - b.createdAt);
  }

  async outboxCount() {
    return req(this.db.transaction("outbox").objectStore("outbox").count());
  }

  /** 中繼站確認收下：移出待送匣、記下流水號。 */
  async markPublished(id, seq) {
    const tx = this.db.transaction(["outbox", "history"], "readwrite");
    tx.objectStore("outbox").delete(id);
    const h = tx.objectStore("history");
    const row = await req(h.get(id));
    if (row) h.put({ ...row, seq, confirmed: true });
    await done(tx);
  }

  /** 收到一則通知：寫紀錄並推進流水號，在同一個交易裡。重複的回 false。 */
  async recordIncoming(id, seq, fromDevice, notice, at) {
    const tx = this.db.transaction(["kv", "history"], "readwrite");
    const h = tx.objectStore("history");
    const exists = await req(h.getKey(id));
    if (exists === undefined) h.put({ id, seq, outgoing: false, fromDevice, notice, at, confirmed: true });
    const next = Math.max(this.lastSeq, seq);
    tx.objectStore("kv").put(next, "lastSeq");
    await done(tx);
    this.lastSeq = next;
    return exists === undefined;
  }

  /** 只推進流水號（自己送出的、或解不開的通知）。 */
  async advanceSeq(seq) {
    const next = Math.max(this.lastSeq, seq);
    if (next === this.lastSeq) return;
    await this.set("lastSeq", next);
    this.lastSeq = next;
  }

  /** [from, to) 之間的紀錄，新的在前。 */
  async historyBetween(fromMs, toMs) {
    const range = IDBKeyRange.bound(fromMs, toMs, false, true);
    const rows = await req(this.db.transaction("history").objectStore("history").index("at").getAll(range));
    return rows.sort((a, b) => b.at - a.at);
  }

  async pruneHistory(now = Date.now()) {
    const tx = this.db.transaction("history", "readwrite");
    const idx = tx.objectStore("history").index("at");
    const cursorReq = idx.openCursor(IDBKeyRange.upperBound(now - HISTORY_RETENTION_MS, true));
    cursorReq.onsuccess = () => {
      const c = cursorReq.result;
      if (!c) return;
      if (c.value.confirmed) c.delete();
      c.continue();
    };
    await done(tx);
  }
}
