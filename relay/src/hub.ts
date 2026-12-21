// 診所中繼站的核心邏輯：發流水號、記錄每台電腦收到哪裡、補送、清除。
// 這裡不碰 WebSocket 也不碰 Cloudflare，只透過 Sql 介面讀寫，
// 所以同一份程式在 Durable Object 裡跑，也能在 Node 的 SQLite 上測試。
//
// 中繼站只看得到加密後的 body，看不到病人資料。

export interface Sql {
  all<T = Record<string, unknown>>(query: string, ...params: unknown[]): T[];
}

export interface Device {
  id: string;
  name: string;
  ackSeq: number;
  revoked: boolean;
}

export interface RelayMessage {
  seq: number;
  id: string;
  kind: string;
  from: string;
  ts: number;
  body: string;
}

export const MAX_BODY_CHARS = 64 * 1024;
/** 一份加密名單最長 512 KB（約 2000 位病人）。 */
export const MAX_ROSTER_CHARS = 512 * 1024;
/** 名單只保留一天：隔天就是舊的了。 */
export const ROSTER_RETENTION_MS = 24 * 60 * 60 * 1000;
export const RETENTION_MS = 7 * 24 * 60 * 60 * 1000;
export const KINDS = ["appt"] as const;

/** 某台電腦最新的一份加密掛號名單。不進流水號、不補舊版，只留最新的。 */
export interface RosterShare {
  from: string;
  ts: number;
  body: string;
}

export class HubError extends Error {
  constructor(public code: string) {
    super(code);
  }
}

export class Hub {
  constructor(
    private sql: Sql,
    private now: () => number = Date.now,
  ) {
    this.sql.all(`CREATE TABLE IF NOT EXISTS meta (k TEXT PRIMARY KEY, v TEXT NOT NULL)`);
    this.sql.all(`CREATE TABLE IF NOT EXISTS devices (
      id TEXT PRIMARY KEY, name TEXT NOT NULL, token_hash TEXT NOT NULL,
      ack_seq INTEGER NOT NULL, revoked INTEGER NOT NULL DEFAULT 0, created_at INTEGER NOT NULL)`);
    this.sql.all(`CREATE TABLE IF NOT EXISTS messages (
      seq INTEGER PRIMARY KEY, id TEXT NOT NULL UNIQUE, kind TEXT NOT NULL,
      sender TEXT NOT NULL, ts INTEGER NOT NULL, body TEXT NOT NULL)`);
    this.sql.all(`CREATE TABLE IF NOT EXISTS rosters (
      device TEXT PRIMARY KEY, ts INTEGER NOT NULL, body TEXT NOT NULL)`);
  }

  isInitialized(): boolean {
    return this.meta("initialized") === "1";
  }

  /** 建立診所，同時登記第一台電腦。只能做一次。 */
  async initialize(firstDeviceName: string): Promise<{ deviceId: string; token: string; latestSeq: number }> {
    if (this.isInitialized()) throw new HubError("already_initialized");
    this.setMeta("initialized", "1");
    this.setMeta("latest_seq", "0");
    return this.addDevice(firstDeviceName);
  }

  /** 登記一台新電腦。它從現在的最新流水號開始收，不會收到加入前的舊通知。 */
  async addDevice(name: string): Promise<{ deviceId: string; token: string; latestSeq: number }> {
    if (!this.isInitialized()) throw new HubError("not_initialized");
    const cleanName = cleanDeviceName(name);
    const deviceId = randomId(9);
    const token = randomId(32);
    const latestSeq = this.latestSeq();
    this.sql.all(
      `INSERT INTO devices (id, name, token_hash, ack_seq, revoked, created_at) VALUES (?, ?, ?, ?, 0, ?)`,
      deviceId, cleanName, await sha256Hex(token), latestSeq, this.now(),
    );
    return { deviceId, token, latestSeq };
  }

  async authenticate(deviceId: string, token: string): Promise<Device | null> {
    const row = this.sql.all<{ token_hash: string }>(
      `SELECT token_hash FROM devices WHERE id = ? AND revoked = 0`, deviceId,
    )[0];
    if (!row) return null;
    const hash = await sha256Hex(token);
    return timingSafeEqual(hash, row.token_hash) ? this.device(deviceId) : null;
  }

  device(deviceId: string): Device | null {
    const r = this.sql.all<{ id: string; name: string; ack_seq: number; revoked: number }>(
      `SELECT id, name, ack_seq, revoked FROM devices WHERE id = ?`, deviceId,
    )[0];
    return r ? { id: r.id, name: r.name, ackSeq: Number(r.ack_seq), revoked: r.revoked === 1 } : null;
  }

  devices(): Device[] {
    return this.sql
      .all<{ id: string; name: string; ack_seq: number; revoked: number }>(
        `SELECT id, name, ack_seq, revoked FROM devices ORDER BY created_at`,
      )
      .map((r) => ({ id: r.id, name: r.name, ackSeq: Number(r.ack_seq), revoked: r.revoked === 1 }));
  }

  revokeDevice(deviceId: string): void {
    this.sql.all(`UPDATE devices SET revoked = 1 WHERE id = ?`, deviceId);
    this.sql.all(`DELETE FROM rosters WHERE device = ?`, deviceId);
    this.prune();
  }

  latestSeq(): number {
    return Number(this.meta("latest_seq") ?? "0");
  }

  /**
   * 收下一則通知並給流水號。同一個 id 重送時（例如斷線後不確定有沒有送到）
   * 回傳原本的流水號，不會變成兩則。
   */
  publish(deviceId: string, id: string, kind: string, body: string): { message: RelayMessage; duplicate: boolean } {
    if (!isUuid(id)) throw new HubError("bad_id");
    if (!(KINDS as readonly string[]).includes(kind)) throw new HubError("bad_kind");
    if (typeof body !== "string" || body.length === 0 || body.length > MAX_BODY_CHARS) throw new HubError("bad_body");

    const existing = this.sql.all<MessageRow>(`SELECT * FROM messages WHERE id = ?`, id)[0];
    if (existing) return { message: toMessage(existing), duplicate: true };

    const seq = this.latestSeq() + 1;
    const ts = this.now();
    this.sql.all(
      `INSERT INTO messages (seq, id, kind, sender, ts, body) VALUES (?, ?, ?, ?, ?, ?)`,
      seq, id, kind, deviceId, ts, body,
    );
    this.setMeta("latest_seq", String(seq));
    return { message: { seq, id, kind, from: deviceId, ts, body }, duplicate: false };
  }

  /** 某台電腦重連時，把 afterSeq 之後還留著的通知依序補給它。 */
  pendingFor(afterSeq: number, limit = 500): RelayMessage[] {
    return this.sql
      .all<MessageRow>(`SELECT * FROM messages WHERE seq > ? ORDER BY seq LIMIT ?`, afterSeq, limit)
      .map(toMessage);
  }

  /** 記下這台電腦已收到 seq（含）以前的全部通知。只會往前，不會倒退。 */
  ack(deviceId: string, seq: number): void {
    if (!Number.isInteger(seq) || seq < 0) throw new HubError("bad_seq");
    const capped = Math.min(seq, this.latestSeq());
    this.sql.all(`UPDATE devices SET ack_seq = MAX(ack_seq, ?) WHERE id = ?`, capped, deviceId);
    this.prune();
  }

  /** 所有在用的電腦都收到的通知就刪掉；超過 7 天的也刪掉。 */
  prune(): void {
    const row = this.sql.all<{ m: number | null }>(`SELECT MIN(ack_seq) AS m FROM devices WHERE revoked = 0`)[0];
    const minAck = row?.m == null ? this.latestSeq() : Number(row.m);
    this.sql.all(`DELETE FROM messages WHERE seq <= ?`, minAck);
    this.sql.all(`DELETE FROM messages WHERE ts < ?`, this.now() - RETENTION_MS);
  }

  /**
   * 記下某台電腦最新的加密名單（蓋掉它上一份）。平板開著時中繼站會即時轉給它，
   * 平板之後才連上的話，從這裡拿每台電腦最新的一份。
   */
  setRoster(deviceId: string, body: unknown): RosterShare {
    if (typeof body !== "string" || body.length === 0 || body.length > MAX_ROSTER_CHARS) throw new HubError("bad_body");
    const ts = this.now();
    this.sql.all(
      `INSERT INTO rosters (device, ts, body) VALUES (?, ?, ?) ON CONFLICT(device) DO UPDATE SET ts = excluded.ts, body = excluded.body`,
      deviceId, ts, body,
    );
    return { from: deviceId, ts, body };
  }

  /** 每台在用的電腦最新的一份名單（一天內的）。 */
  rosters(): RosterShare[] {
    this.sql.all(`DELETE FROM rosters WHERE ts < ?`, this.now() - ROSTER_RETENTION_MS);
    return this.sql
      .all<{ device: string; ts: number; body: string }>(
        `SELECT r.device, r.ts, r.body FROM rosters r JOIN devices d ON d.id = r.device WHERE d.revoked = 0 ORDER BY r.ts`,
      )
      .map((r) => ({ from: r.device, ts: Number(r.ts), body: r.body }));
  }

  storedCount(): number {
    return Number(this.sql.all<{ c: number }>(`SELECT COUNT(*) AS c FROM messages`)[0].c);
  }

  private meta(k: string): string | null {
    const r = this.sql.all<{ v: string }>(`SELECT v FROM meta WHERE k = ?`, k)[0];
    return r ? r.v : null;
  }

  private setMeta(k: string, v: string): void {
    this.sql.all(`INSERT INTO meta (k, v) VALUES (?, ?) ON CONFLICT(k) DO UPDATE SET v = excluded.v`, k, v);
  }
}

interface MessageRow {
  seq: number;
  id: string;
  kind: string;
  sender: string;
  ts: number;
  body: string;
}

function toMessage(r: MessageRow): RelayMessage {
  return { seq: Number(r.seq), id: r.id, kind: r.kind, from: r.sender, ts: Number(r.ts), body: r.body };
}

export function cleanDeviceName(name: unknown): string {
  if (typeof name !== "string") throw new HubError("bad_name");
  const trimmed = name.replace(/[\u0000-\u001f\u007f]/g, "").trim();
  if (trimmed.length < 1 || trimmed.length > 40) throw new HubError("bad_name");
  return trimmed;
}

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
export function isUuid(v: unknown): v is string {
  return typeof v === "string" && UUID.test(v);
}

export function randomId(bytes: number): string {
  const b = new Uint8Array(bytes);
  crypto.getRandomValues(b);
  return base64Url(b);
}

export function base64Url(b: Uint8Array): string {
  let s = "";
  for (const x of b) s += String.fromCharCode(x);
  return btoa(s).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
}

export async function sha256Hex(text: string): Promise<string> {
  const d = new Uint8Array(await crypto.subtle.digest("SHA-256", new TextEncoder().encode(text)));
  return Array.from(d, (x) => x.toString(16).padStart(2, "0")).join("");
}

function timingSafeEqual(a: string, b: string): boolean {
  if (a.length !== b.length) return false;
  let diff = 0;
  for (let i = 0; i < a.length; i++) diff |= a.charCodeAt(i) ^ b.charCodeAt(i);
  return diff === 0;
}
