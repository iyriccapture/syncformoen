// 和中繼站保持連線（同電腦端 RelayConnection.cs）：
// 斷線自動重連（1、2、4… 秒，最長 30 秒），重連後先補收漏掉的通知、再送待送匣。
// 平板螢幕關掉時瀏覽器常會切斷連線；回到畫面或網路恢復時立刻重連並補收。

import { KIND_APPT, KIND_ROSTER, decryptBody, encryptBody, noticeFromBytes, noticeToBytes, rosterFromBytes, validateNotice } from "./core.js";

const PING_MS = 20_000;
const DEAD_MS = 45_000;
const CONNECT_TIMEOUT_MS = 15_000;
const MAX_BACKOFF_MS = 30_000;

/** crypto.randomUUID 要 iOS 15.4 以上；舊 iPad 用 getRandomValues 自己組。 */
function uuid() {
  if (crypto.randomUUID) return crypto.randomUUID();
  const b = crypto.getRandomValues(new Uint8Array(16));
  b[6] = (b[6] & 0x0f) | 0x40;
  b[8] = (b[8] & 0x3f) | 0x80;
  const h = Array.from(b, (x) => x.toString(16).padStart(2, "0")).join("");
  return `${h.slice(0, 8)}-${h.slice(8, 12)}-${h.slice(12, 16)}-${h.slice(16, 20)}-${h.slice(20)}`;
}

export class RelayConnection extends EventTarget {
  constructor(config, store, log = () => {}) {
    super();
    this.config = config;
    this.store = store;
    this.log = log;
    this.state = "offline";
    this.ws = null;
    this.welcomed = false;
    this.attempt = 0;
    this.timer = null;
    this.stopped = false;
    this.queue = Promise.resolve(); // 收到的訊息依序處理
    this.lastInbound = 0;
  }

  start() {
    this.stopped = false;
    this.connect();
    this.heartbeat = setInterval(() => this.tick(), PING_MS);
    this.onWake = () => {
      if (document.visibilityState === "visible") this.kick();
    };
    this.onOnline = () => this.kick();
    document.addEventListener("visibilitychange", this.onWake);
    window.addEventListener("online", this.onOnline);
    window.addEventListener("pageshow", this.onOnline);
  }

  stop() {
    this.stopped = true;
    clearInterval(this.heartbeat);
    clearTimeout(this.timer);
    document.removeEventListener("visibilitychange", this.onWake);
    window.removeEventListener("online", this.onOnline);
    window.removeEventListener("pageshow", this.onOnline);
    this.ws?.close(1000, "bye");
    this.ws = null;
  }

  /** 回到畫面、網路恢復：連線看起來不健康就馬上重連，不等退避時間。 */
  kick() {
    if (this.stopped) return;
    if (this.state === "connected") {
      this.sendJson({ t: "ping" });
      return;
    }
    this.attempt = 0;
    clearTimeout(this.timer);
    if (!this.ws) this.connect();
  }

  setState(s) {
    if (this.state === s) return;
    this.state = s;
    this.log("state " + s);
    this.dispatchEvent(new CustomEvent("state", { detail: s }));
  }

  connect() {
    if (this.stopped || this.ws) return;
    this.setState("connecting");
    const url = this.config.relayUrl.replace(/^http/, "ws") + "/ws";
    let ws;
    try {
      ws = new WebSocket(url, ["syncformoen", "cred." + this.credential]);
    } catch (e) {
      this.log("connect failed " + e);
      this.scheduleReconnect();
      return;
    }
    this.ws = ws;
    this.welcomed = false;
    const connectTimer = setTimeout(() => {
      if (ws.readyState !== WebSocket.OPEN) ws.close();
    }, CONNECT_TIMEOUT_MS);

    ws.onopen = () => {
      clearTimeout(connectTimer);
      this.lastInbound = Date.now();
      this.log("connected");
      this.sendJson({ t: "hello", lastSeq: this.store.lastSeq });
    };
    ws.onmessage = (e) => {
      this.lastInbound = Date.now();
      let m;
      try {
        m = JSON.parse(e.data);
      } catch {
        return;
      }
      this.queue = this.queue.then(() => this.handle(ws, m)).catch((err) => {
        this.log("handle failed: " + err.message);
        if (ws === this.ws) ws.close(4000, "resync");
      });
    };
    ws.onclose = (e) => {
      clearTimeout(connectTimer);
      if (ws !== this.ws) return;
      this.ws = null;
      this.welcomed = false;
      this.log(`closed ${e.code} ${e.reason}`);
      if (e.code === 4003) {
        this.stopped = true;
        this.setState("offline");
        this.dispatchEvent(new CustomEvent("problem", { detail: "這台已經被移出診所，請重新加入" }));
        return;
      }
      this.scheduleReconnect();
    };
    ws.onerror = () => {};
  }

  get credential() {
    return `${this.config.clinicId}.${this.config.deviceId}.${this.config.token}`;
  }

  scheduleReconnect() {
    if (this.stopped) return;
    this.setState("offline");
    const base = Math.min(MAX_BACKOFF_MS, 1000 * 2 ** Math.min(this.attempt++, 10));
    const delay = base * (0.8 + Math.random() * 0.4);
    this.log(`reconnect in ${(delay / 1000).toFixed(1)}s`);
    clearTimeout(this.timer);
    this.timer = setTimeout(() => this.connect(), delay);
  }

  tick() {
    if (!this.ws || this.ws.readyState !== WebSocket.OPEN) return;
    if (Date.now() - this.lastInbound > DEAD_MS) {
      this.log("no reply, reconnecting");
      const ws = this.ws;
      this.ws = null;
      ws.close();
      this.welcomed = false;
      this.scheduleReconnect();
      return;
    }
    this.sendJson({ t: "ping" });
  }

  sendJson(payload, ws = this.ws) {
    if (!ws || ws.readyState !== WebSocket.OPEN) return false;
    try {
      ws.send(JSON.stringify(payload));
      return true;
    } catch {
      return false;
    }
  }

  /** 送出通知：先加密存進待送匣（斷線、關掉分頁都不會丟），連線中就立刻送。 */
  async send(notice) {
    const error = validateNotice(notice);
    if (error) throw new Error(error);
    const id = uuid();
    const body = await encryptBody(this.config.key, this.config.clinicId, KIND_APPT, noticeToBytes(notice));
    const item = { id, kind: KIND_APPT, body, notice, createdAt: Date.now() };
    await this.store.enqueue(item);
    if (this.welcomed) this.publish(item);
    return id;
  }

  publish(item, ws = this.ws) {
    return this.sendJson({ t: "pub", id: item.id, kind: item.kind, body: item.body }, ws);
  }

  async handle(ws, m) {
    if (ws !== this.ws) return;
    switch (m.t) {
      case "welcome": {
        this.welcomed = true;
        this.attempt = 0;
        this.setState("connected");
        const pending = await this.store.pendingOutbox();
        this.log(`welcome latestSeq=${m.latestSeq} mine=${this.store.lastSeq} outbox=${pending.length}`);
        for (const item of pending) this.publish(item, ws);
        break;
      }
      case "msg":
        // 歡迎訊息之前推來的即時通知先不處理：補送會依序再送一次。
        if (this.welcomed) await this.handleMessage(ws, m);
        break;
      case "roster": {
        // 診所電腦即時分享的掛號名單
        if (m.from === this.config.deviceId) break;
        let roster = null;
        try {
          roster = rosterFromBytes(await decryptBody(this.config.key, this.config.clinicId, KIND_ROSTER, m.body));
        } catch (e) {
          this.log("could not read roster: " + e.name);
        }
        if (roster) this.dispatchEvent(new CustomEvent("roster", { detail: { from: m.from, roster } }));
        break;
      }
      case "puback":
        await this.store.markPublished(m.id, m.seq);
        this.dispatchEvent(new CustomEvent("published", { detail: { id: m.id, seq: m.seq } }));
        break;
      case "error":
        this.log("relay error " + m.code);
        if (m.id && ["bad_body", "bad_kind", "bad_id"].includes(m.code)) {
          await this.store.markPublished(m.id, 0);
          this.dispatchEvent(new CustomEvent("problem", { detail: `有一則通知被中繼站拒收（${m.code}）` }));
        }
        break;
    }
  }

  async handleMessage(ws, m) {
    const seq = Number(m.seq);
    const last = this.store.lastSeq;
    if (seq <= last) {
      this.sendJson({ t: "ack", seq: last }, ws);
      return;
    }
    if (seq > last + 1) throw new Error(`gap: have ${last}, got ${seq}`);

    if (m.from === this.config.deviceId) {
      await this.store.markPublished(m.id, seq);
      await this.store.advanceSeq(seq);
    } else if (m.kind === KIND_APPT) {
      let notice = null;
      try {
        notice = noticeFromBytes(await decryptBody(this.config.key, this.config.clinicId, m.kind, m.body));
      } catch (e) {
        this.log(`could not read message ${seq}: ${e.name}`);
      }
      if (notice) {
        const isNew = await this.store.recordIncoming(m.id, seq, m.from, notice, Number(m.ts));
        if (isNew) this.dispatchEvent(new CustomEvent("notice", { detail: { id: m.id, seq, notice, at: Number(m.ts) } }));
      } else {
        await this.store.advanceSeq(seq);
        this.dispatchEvent(new CustomEvent("problem", { detail: "收到一則無法解開的通知，可能是診所金鑰不一致" }));
      }
    } else {
      await this.store.advanceSeq(seq);
    }
    this.sendJson({ t: "ack", seq }, ws);
  }
}
