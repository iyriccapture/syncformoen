import { DatabaseSync } from "node:sqlite";
import { describe, expect, it } from "vitest";
import { Hub, HubError, RETENTION_MS, type Sql } from "../src/hub";

function memorySql(): Sql {
  const db = new DatabaseSync(":memory:");
  return {
    all<T>(query: string, ...params: unknown[]): T[] {
      const stmt = db.prepare(query);
      const reads = /^\s*SELECT/i.test(query);
      return (reads ? stmt.all(...(params as never[])) : (stmt.run(...(params as never[])), [])) as T[];
    },
  };
}

const ID1 = "11111111-1111-4111-8111-111111111111";
const ID2 = "22222222-2222-4222-8222-222222222222";
const ID3 = "33333333-3333-4333-8333-333333333333";

async function clinic(now = () => 1_000_000) {
  const hub = new Hub(memorySql(), now);
  const a = await hub.initialize("櫃檯A");
  const b = await hub.addDevice("診間B");
  return { hub, a, b };
}

describe("Hub", () => {
  it("只能初始化一次", async () => {
    const { hub } = await clinic();
    await expect(hub.initialize("again")).rejects.toThrow(HubError);
  });

  it("未初始化前不能加電腦", async () => {
    const hub = new Hub(memorySql());
    await expect(hub.addDevice("x")).rejects.toThrow("not_initialized");
  });

  it("用正確的 token 才能登入，撤銷後就不行", async () => {
    const { hub, a } = await clinic();
    expect((await hub.authenticate(a.deviceId, a.token))?.name).toBe("櫃檯A");
    expect(await hub.authenticate(a.deviceId, a.token + "x")).toBeNull();
    expect(await hub.authenticate("nope", a.token)).toBeNull();
    hub.revokeDevice(a.deviceId);
    expect(await hub.authenticate(a.deviceId, a.token)).toBeNull();
  });

  it("依序發流水號", async () => {
    const { hub, a } = await clinic();
    expect(hub.publish(a.deviceId, ID1, "appt", "x").message.seq).toBe(1);
    expect(hub.publish(a.deviceId, ID2, "appt", "y").message.seq).toBe(2);
    expect(hub.latestSeq()).toBe(2);
  });

  it("同一個 id 重送不會變成兩則", async () => {
    const { hub, a } = await clinic();
    const first = hub.publish(a.deviceId, ID1, "appt", "x");
    const again = hub.publish(a.deviceId, ID1, "appt", "x");
    expect(again.duplicate).toBe(true);
    expect(again.message.seq).toBe(first.message.seq);
    expect(hub.latestSeq()).toBe(1);
  });

  it("拒收格式不對的通知", async () => {
    const { hub, a } = await clinic();
    expect(() => hub.publish(a.deviceId, "not-a-uuid", "appt", "x")).toThrow("bad_id");
    expect(() => hub.publish(a.deviceId, ID1, "other", "x")).toThrow("bad_kind");
    expect(() => hub.publish(a.deviceId, ID1, "appt", "")).toThrow("bad_body");
    expect(() => hub.publish(a.deviceId, ID1, "appt", "x".repeat(70_000))).toThrow("bad_body");
  });

  it("斷線重連時補送之後的全部通知", async () => {
    const { hub, a } = await clinic();
    hub.publish(a.deviceId, ID1, "appt", "1");
    hub.publish(a.deviceId, ID2, "appt", "2");
    hub.publish(a.deviceId, ID3, "appt", "3");
    expect(hub.pendingFor(1).map((m) => m.body)).toEqual(["2", "3"]);
  });

  it("所有電腦都確認收到後才刪除", async () => {
    const { hub, a, b } = await clinic();
    hub.publish(a.deviceId, ID1, "appt", "1");
    hub.ack(a.deviceId, 1);
    expect(hub.storedCount()).toBe(1);
    hub.ack(b.deviceId, 1);
    expect(hub.storedCount()).toBe(0);
  });

  it("確認只會往前，不會倒退", async () => {
    const { hub, a, b } = await clinic();
    hub.publish(a.deviceId, ID1, "appt", "1");
    hub.publish(a.deviceId, ID2, "appt", "2");
    hub.ack(b.deviceId, 2);
    hub.ack(b.deviceId, 1);
    expect(hub.device(b.deviceId)?.ackSeq).toBe(2);
  });

  it("確認不能超過最新流水號", async () => {
    const { hub, b } = await clinic();
    hub.ack(b.deviceId, 99);
    expect(hub.device(b.deviceId)?.ackSeq).toBe(0);
  });

  it("新加入的電腦不會收到加入前的通知，也不擋住清除", async () => {
    const { hub, a, b } = await clinic();
    hub.publish(a.deviceId, ID1, "appt", "1");
    const c = await hub.addDevice("新電腦");
    expect(c.latestSeq).toBe(1);
    hub.ack(a.deviceId, 1);
    hub.ack(b.deviceId, 1);
    expect(hub.storedCount()).toBe(0);
  });

  it("撤銷的電腦不擋住清除", async () => {
    const { hub, a, b } = await clinic();
    hub.publish(a.deviceId, ID1, "appt", "1");
    hub.ack(a.deviceId, 1);
    hub.revokeDevice(b.deviceId);
    expect(hub.storedCount()).toBe(0);
  });

  it("超過 7 天的通知即使沒人確認也會刪掉", async () => {
    let t = 1_000_000;
    const { hub, a } = await clinic(() => t);
    hub.publish(a.deviceId, ID1, "appt", "1");
    t += RETENTION_MS + 1;
    hub.prune();
    expect(hub.storedCount()).toBe(0);
  });

  it("電腦名稱要 1 到 40 字", async () => {
    const { hub } = await clinic();
    await expect(hub.addDevice("   ")).rejects.toThrow("bad_name");
    await expect(hub.addDevice("x".repeat(41))).rejects.toThrow("bad_name");
  });
});

describe("掛號名單", () => {
  it("每台電腦只留最新一份，撤銷的電腦不給", async () => {
    let t = 1_000_000;
    const { hub, a, b } = await clinic(() => t);
    hub.setRoster(a.deviceId, "r1");
    t += 1000;
    hub.setRoster(a.deviceId, "r2");
    hub.setRoster(b.deviceId, "rb");
    expect(hub.rosters()).toEqual([
      { from: a.deviceId, ts: 1_001_000, body: "r2" },
      { from: b.deviceId, ts: 1_001_000, body: "rb" },
    ]);
    hub.revokeDevice(b.deviceId);
    expect(hub.rosters().map((r) => r.body)).toEqual(["r2"]);
  });

  it("超過一天的名單不再給；空的或太大的拒收", async () => {
    let t = 1_000_000;
    const { hub, a } = await clinic(() => t);
    hub.setRoster(a.deviceId, "r1");
    t += 24 * 60 * 60 * 1000 + 1;
    expect(hub.rosters()).toEqual([]);
    expect(() => hub.setRoster(a.deviceId, "")).toThrow("bad_body");
    expect(() => hub.setRoster(a.deviceId, "x".repeat(512 * 1024 + 1))).toThrow("bad_body");
  });

  it("名單不佔流水號", async () => {
    const { hub, a } = await clinic();
    hub.setRoster(a.deviceId, "r1");
    expect(hub.latestSeq()).toBe(0);
  });
});
