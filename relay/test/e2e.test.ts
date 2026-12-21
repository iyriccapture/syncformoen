// 對真的中繼站做端對端測試（本機 wrangler dev 或已部署的網址）。
//   終端機 1：npm run dev
//   終端機 2：RELAY_URL=http://127.0.0.1:8787 ADMIN_TOKEN=dev-admin-token npm run test:e2e
import { randomUUID, randomBytes } from "node:crypto";
import { describe, expect, it } from "vitest";

const BASE = process.env.RELAY_URL ?? "";
const ADMIN = process.env.ADMIN_TOKEN ?? "";

type Msg = Record<string, unknown>;

class Peer {
  private ws!: WebSocket;
  private inbox: Msg[] = [];
  private waiters: Array<() => void> = [];

  constructor(private credential: string, private viaProtocol = false) {}

  open(): Promise<void> {
    const url = BASE.replace(/^http/, "ws") + "/ws";
    // 網頁版（瀏覽器）不能帶標頭，憑證放在子協定裡；電腦端用 Authorization 標頭（Node 的 undici 可以帶）
    this.ws = this.viaProtocol
      ? new WebSocket(url, ["syncformoen", `cred.${this.credential}`])
      : new WebSocket(url, { headers: { Authorization: `Bearer ${this.credential}` } } as never);
    this.ws.addEventListener("message", (e) => {
      this.inbox.push(JSON.parse(String(e.data)));
      this.waiters.splice(0).forEach((w) => w());
    });
    return new Promise((resolve, reject) => {
      this.ws.addEventListener("open", () => resolve(), { once: true });
      this.ws.addEventListener("error", () => reject(new Error("ws error")), { once: true });
    });
  }

  send(m: Msg) {
    this.ws.send(JSON.stringify(m));
  }

  async next(pred: (m: Msg) => boolean, timeoutMs = 5000): Promise<Msg> {
    const deadline = Date.now() + timeoutMs;
    for (;;) {
      const i = this.inbox.findIndex(pred);
      if (i >= 0) return this.inbox.splice(i, 1)[0];
      const left = deadline - Date.now();
      if (left <= 0) throw new Error("timeout waiting for message; inbox=" + JSON.stringify(this.inbox));
      await new Promise<void>((r) => {
        this.waiters.push(r);
        setTimeout(r, left);
      });
    }
  }

  close(): Promise<void> {
    return new Promise((r) => {
      this.ws.addEventListener("close", () => r(), { once: true });
      this.ws.close(1000);
    });
  }
}

async function post(path: string, body: unknown, auth?: string) {
  const res = await fetch(BASE + path, {
    method: "POST",
    headers: { "Content-Type": "application/json", ...(auth ? { Authorization: `Bearer ${auth}` } : {}) },
    body: JSON.stringify(body),
  });
  return { status: res.status, body: (await res.json()) as Record<string, any> };
}

describe.skipIf(!BASE)("中繼站端對端", () => {
  it("建立診所、配對、即時推播、斷線補送、重送不重複", async () => {
    expect((await post("/api/clinics", { deviceName: "A" }, "wrong")).status).toBe(401);

    const created = await post("/api/clinics", { deviceName: "櫃檯A" }, ADMIN);
    expect(created.status).toBe(200);
    const { clinicId } = created.body;
    const credA = `${clinicId}.${created.body.deviceId}.${created.body.token}`;

    // 配對：A 登記一組配對碼，B 用它加入；同一組不能用第二次
    const lookupId = randomBytes(32).toString("hex");
    const pairing = { lookupId, salt: "c2FsdA", wrappedKey: "d3JhcHBlZA" };
    expect((await post("/api/pairing", pairing, credA + "x")).status).toBe(401);
    expect((await post("/api/pairing", pairing, credA)).status).toBe(200);
    const joined = await post("/api/pairing/redeem", { lookupId, deviceName: "診間B" });
    expect(joined.status).toBe(200);
    expect(joined.body.clinicId).toBe(clinicId);
    expect(joined.body.wrappedKey).toBe("d3JhcHBlZA");
    expect((await post("/api/pairing/redeem", { lookupId, deviceName: "C" })).status).toBe(404);
    const credB = `${clinicId}.${joined.body.deviceId}.${joined.body.token}`;

    // 錯的憑證連不上
    await expect(new Peer(credA + "x").open()).rejects.toThrow();

    const a = new Peer(credA);
    const b = new Peer(credB);
    await a.open();
    await b.open();
    a.send({ t: "hello", lastSeq: 0 });
    b.send({ t: "hello", lastSeq: joined.body.latestSeq });
    await a.next((m) => m.t === "welcome");
    await b.next((m) => m.t === "welcome");

    // 心跳
    a.send({ t: "ping" });
    await a.next((m) => m.t === "pong");

    // A 送出，B 即時收到
    const id1 = randomUUID();
    const t0 = Date.now();
    a.send({ t: "pub", id: id1, kind: "appt", body: "ciphertext-1" });
    expect((await a.next((m) => m.t === "puback")).seq).toBe(1);
    const got = await b.next((m) => m.t === "msg");
    expect(got).toMatchObject({ seq: 1, id: id1, kind: "appt", body: "ciphertext-1" });
    console.log(`本機送達時間 ${Date.now() - t0} ms`);
    b.send({ t: "ack", seq: 1 });

    // B 斷線期間 A 送了兩則，B 重連後依序補到
    await b.close();
    const id2 = randomUUID();
    const id3 = randomUUID();
    a.send({ t: "pub", id: id2, kind: "appt", body: "ciphertext-2" });
    a.send({ t: "pub", id: id3, kind: "appt", body: "ciphertext-3" });
    await a.next((m) => m.t === "puback" && m.id === id3);

    const b2 = new Peer(credB);
    await b2.open();
    b2.send({ t: "hello", lastSeq: 1 });
    expect((await b2.next((m) => m.t === "msg")).seq).toBe(2);
    expect((await b2.next((m) => m.t === "msg")).seq).toBe(3);

    // A 不確定有沒有送到而重送同一則：流水號不變
    a.send({ t: "pub", id: id2, kind: "appt", body: "ciphertext-2" });
    expect((await a.next((m) => m.t === "puback" && m.id === id2)).seq).toBe(2);

    // 格式不對的通知會被拒
    a.send({ t: "pub", id: "nope", kind: "appt", body: "x" });
    expect((await a.next((m) => m.t === "error")).code).toBe("bad_id");

    // 網頁版：憑證放在 WebSocket 子協定裡也能連，伺服器回應 syncformoen 子協定
    await expect(new Peer(credB + "x", true).open()).rejects.toThrow();
    const web = new Peer(credB, true);
    await web.open();
    expect((web as any).ws.protocol).toBe("syncformoen");
    web.send({ t: "hello", lastSeq: 3 });
    await web.next((m) => m.t === "welcome");
    const id4 = randomUUID();
    a.send({ t: "pub", id: id4, kind: "appt", body: "ciphertext-4" });
    expect(await web.next((m) => m.t === "msg")).toMatchObject({ seq: 4, id: id4 });
    await web.close();

    await a.close();
    await b2.close();
  }, 30_000);
});
