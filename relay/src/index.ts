// Cloudflare Worker 入口與兩個 Durable Object。
//
//   ClinicHub   每間診所一個：保存電腦名單和還沒被全部收到的加密通知，經 WebSocket 即時推播。
//   PairingSlot 每個配對碼一個：暫存 10 分鐘，被用掉一次就刪除。
//
// 路由：
//   GET  /health                  健康檢查
//   POST /api/clinics             建立診所（需管理員密碼 ADMIN_TOKEN）
//   POST /api/pairing             已加入的電腦登記一組配對碼
//   POST /api/pairing/redeem      新電腦用配對碼加入
//   GET  /ws                      WebSocket 連線
//   其他路徑                       網頁版（web/ 資料夾，平板用），由 Cloudflare 靜態資源直接送出

import { DurableObject } from "cloudflare:workers";
import { Hub, HubError, cleanDeviceName, isUuid, type Sql } from "./hub";

export interface Env {
  CLINIC: DurableObjectNamespace<ClinicHub>;
  PAIRING: DurableObjectNamespace<PairingSlot>;
  ADMIN_TOKEN?: string;
}

const PAIRING_TTL_MS = 10 * 60 * 1000;
const LOOKUP_ID = /^[0-9a-f]{64}$/;
const B64 = /^[A-Za-z0-9+/=_-]{1,512}$/;

export default {
  async fetch(request: Request, env: Env): Promise<Response> {
    const url = new URL(request.url);
    try {
      if (url.pathname === "/health") return json({ ok: true });

      if (url.pathname === "/api/clinics" && request.method === "POST") {
        if (!env.ADMIN_TOKEN || !safeEqual(bearer(request) ?? "", env.ADMIN_TOKEN)) return error(401, "unauthorized");
        const body = await readJson(request);
        const deviceName = cleanDeviceName(body.deviceName);
        const clinicId = crypto.randomUUID();
        const created = await clinicStub(env, clinicId).initialize(deviceName);
        return json({ clinicId, ...created });
      }

      if (url.pathname === "/api/pairing" && request.method === "POST") {
        const cred = parseCredential(bearer(request));
        if (!cred || !(await clinicStub(env, cred.clinicId).check(cred.deviceId, cred.token))) {
          return error(401, "unauthorized");
        }
        const body = await readJson(request);
        if (!LOOKUP_ID.test(String(body.lookupId)) || !B64.test(String(body.salt)) || !B64.test(String(body.wrappedKey))) {
          return error(400, "bad_request");
        }
        await env.PAIRING.get(env.PAIRING.idFromName(String(body.lookupId))).put({
          clinicId: cred.clinicId,
          salt: String(body.salt),
          wrappedKey: String(body.wrappedKey),
          expiresAt: Date.now() + PAIRING_TTL_MS,
        });
        return json({ ok: true, expiresInSeconds: PAIRING_TTL_MS / 1000 });
      }

      if (url.pathname === "/api/pairing/redeem" && request.method === "POST") {
        const body = await readJson(request);
        if (!LOOKUP_ID.test(String(body.lookupId))) return error(400, "bad_request");
        const deviceName = cleanDeviceName(body.deviceName);
        const slot = await env.PAIRING.get(env.PAIRING.idFromName(String(body.lookupId))).take();
        if (!slot) return error(404, "code_not_found");
        const added = await clinicStub(env, slot.clinicId).addDevice(deviceName);
        return json({ clinicId: slot.clinicId, salt: slot.salt, wrappedKey: slot.wrappedKey, ...added });
      }

      if (url.pathname === "/ws") {
        if (request.headers.get("Upgrade")?.toLowerCase() !== "websocket") return error(426, "expected_websocket");
        // 電腦端用 Authorization 標頭；瀏覽器的 WebSocket 不能帶標頭，改放在子協定裡：
        //   new WebSocket(url, ["syncformoen", "cred.<電腦憑證>"])
        const fromProtocol = credentialFromProtocol(request.headers.get("Sec-WebSocket-Protocol"));
        const cred = parseCredential(bearer(request) ?? fromProtocol);
        if (!cred) return error(401, "unauthorized");
        const headers = new Headers({ Upgrade: "websocket", "X-Device-Id": cred.deviceId, "X-Device-Token": cred.token });
        if (fromProtocol) headers.set("X-Ws-Protocol", WS_PROTOCOL);
        return clinicStub(env, cred.clinicId).fetch(new Request("https://clinic/ws", { headers }));
      }

      return error(404, "not_found");
    } catch (e) {
      if (e instanceof HubError) return error(400, e.code);
      if (e instanceof SyntaxError) return error(400, "bad_json");
      console.error("unexpected", e instanceof Error ? e.message : "unknown");
      return error(500, "internal");
    }
  },
} satisfies ExportedHandler<Env>;

function clinicStub(env: Env, clinicId: string) {
  return env.CLINIC.get(env.CLINIC.idFromName(clinicId));
}

// ---------------------------------------------------------------------------

export class ClinicHub extends DurableObject<Env> {
  private hub: Hub;

  constructor(ctx: DurableObjectState, env: Env) {
    super(ctx, env);
    const storage = ctx.storage.sql;
    const sql: Sql = { all: (q, ...p) => storage.exec(q, ...p).toArray() as never[] };
    this.hub = new Hub(sql);
    // 心跳由 Cloudflare 直接回覆，不用叫醒 Durable Object，也不計費。
    ctx.setWebSocketAutoResponse(new WebSocketRequestResponsePair('{"t":"ping"}', '{"t":"pong"}'));
  }

  async initialize(deviceName: string) {
    return this.hub.initialize(deviceName);
  }

  async addDevice(deviceName: string) {
    return this.hub.addDevice(deviceName);
  }

  async check(deviceId: string, token: string): Promise<boolean> {
    return (await this.hub.authenticate(deviceId, token)) !== null;
  }

  async fetch(request: Request): Promise<Response> {
    const deviceId = request.headers.get("X-Device-Id") ?? "";
    const token = request.headers.get("X-Device-Token") ?? "";
    const device = await this.hub.authenticate(deviceId, token);
    if (!device) return error(401, "unauthorized");

    const pair = new WebSocketPair();
    const [client, server] = Object.values(pair);
    this.ctx.acceptWebSocket(server, [device.id]);
    server.serializeAttachment({ deviceId: device.id });
    const protocol = request.headers.get("X-Ws-Protocol");
    const headers = protocol ? { "Sec-WebSocket-Protocol": protocol } : undefined;
    return new Response(null, { status: 101, webSocket: client, headers });
  }

  async webSocketMessage(ws: WebSocket, data: string | ArrayBuffer): Promise<void> {
    const { deviceId } = ws.deserializeAttachment() as { deviceId: string };
    const device = this.hub.device(deviceId);
    if (!device || device.revoked) {
      ws.close(4003, "revoked");
      return;
    }

    let m: Record<string, unknown>;
    try {
      m = JSON.parse(typeof data === "string" ? data : new TextDecoder().decode(data));
    } catch {
      send(ws, { t: "error", code: "bad_json" });
      return;
    }

    try {
      switch (m.t) {
        case "hello": {
          const lastSeq = toSeq(m.lastSeq);
          this.hub.ack(deviceId, lastSeq);
          send(ws, { t: "welcome", deviceId, latestSeq: this.hub.latestSeq() });
          let after = lastSeq;
          for (;;) {
            const batch = this.hub.pendingFor(after);
            if (batch.length === 0) break;
            for (const msg of batch) send(ws, { t: "msg", ...msg });
            after = batch[batch.length - 1].seq;
          }
          // 再給它每台電腦最新的掛號名單（自己的除外）
          for (const r of this.hub.rosters()) if (r.from !== deviceId) send(ws, { t: "roster", ...r });
          break;
        }
        case "roster": {
          // 電腦端偵測到的掛號名單（加密），只留最新一份，即時轉給其他連線中的裝置（主要是平板）
          const share = this.hub.setRoster(deviceId, m.body);
          const out = { t: "roster", ...share };
          for (const peer of this.ctx.getWebSockets()) if (peer !== ws) send(peer, out);
          break;
        }
        case "pub": {
          const { message, duplicate } = this.hub.publish(deviceId, String(m.id), String(m.kind), m.body as string);
          send(ws, { t: "puback", id: message.id, seq: message.seq });
          const out = { t: "msg", ...message };
          if (duplicate) send(ws, out);
          else for (const peer of this.ctx.getWebSockets()) send(peer, out);
          break;
        }
        case "ack":
          this.hub.ack(deviceId, toSeq(m.seq));
          break;
        default:
          send(ws, { t: "error", code: "bad_type" });
      }
    } catch (e) {
      if (e instanceof HubError) send(ws, { t: "error", code: e.code, id: typeof m.id === "string" ? m.id : undefined });
      else throw e;
    }
  }

  async webSocketClose(ws: WebSocket, code: number): Promise<void> {
    try {
      ws.close(code === 1005 ? 1000 : code, "closing");
    } catch {
      // 已經關了
    }
  }
}

// ---------------------------------------------------------------------------

interface PairingRecord {
  clinicId: string;
  salt: string;
  wrappedKey: string;
  expiresAt: number;
}

export class PairingSlot extends DurableObject<Env> {
  async put(record: PairingRecord): Promise<void> {
    await this.ctx.storage.put("record", record);
    await this.ctx.storage.setAlarm(record.expiresAt);
  }

  /** 取出並立刻刪除：一組配對碼只能用一次。過期的當作不存在。 */
  async take(): Promise<PairingRecord | null> {
    const record = await this.ctx.storage.get<PairingRecord>("record");
    await this.ctx.storage.deleteAll();
    if (!record || record.expiresAt < Date.now()) return null;
    return record;
  }

  async alarm(): Promise<void> {
    await this.ctx.storage.deleteAll();
  }
}

// ---------------------------------------------------------------------------

function send(ws: WebSocket, payload: unknown): void {
  try {
    ws.send(JSON.stringify(payload));
  } catch {
    // 對方已斷線；重連時會補送
  }
}

function toSeq(v: unknown): number {
  const n = Number(v);
  if (!Number.isInteger(n) || n < 0) throw new HubError("bad_seq");
  return n;
}

function bearer(request: Request): string | null {
  const h = request.headers.get("Authorization");
  return h && h.startsWith("Bearer ") ? h.slice(7).trim() : null;
}

const WS_PROTOCOL = "syncformoen";

/** 從 Sec-WebSocket-Protocol 取出 "cred.<電腦憑證>"；一定要同時有 "syncformoen"。 */
function credentialFromProtocol(value: string | null): string | null {
  if (!value) return null;
  const items = value.split(",").map((x) => x.trim());
  if (!items.includes(WS_PROTOCOL)) return null;
  const cred = items.find((x) => x.startsWith("cred."));
  return cred ? cred.slice(5) : null;
}

function parseCredential(value: string | null): { clinicId: string; deviceId: string; token: string } | null {
  if (!value) return null;
  const parts = value.split(".");
  if (parts.length !== 3 || !isUuid(parts[0]) || !parts[1] || !parts[2]) return null;
  return { clinicId: parts[0], deviceId: parts[1], token: parts[2] };
}

async function readJson(request: Request): Promise<Record<string, unknown>> {
  const text = await request.text();
  if (text.length > 4096) throw new HubError("too_large");
  const v = JSON.parse(text);
  if (typeof v !== "object" || v === null || Array.isArray(v)) throw new HubError("bad_json");
  return v as Record<string, unknown>;
}

function safeEqual(a: string, b: string): boolean {
  if (a.length !== b.length) return false;
  let diff = 0;
  for (let i = 0; i < a.length; i++) diff |= a.charCodeAt(i) ^ b.charCodeAt(i);
  return diff === 0;
}

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json; charset=utf-8" } });
}

function error(status: number, code: string): Response {
  return json({ error: code }, status);
}
