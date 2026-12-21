# 中繼站（Cloudflare Workers＋Durable Objects）

診所每台電腦用 WebSocket 連到這裡。中繼站替每則通知編流水號，推給所有電腦，
等每台電腦都回報「已收到」才刪除；斷線的電腦重連時自動補送。
中繼站只經手**加密後**的內容，看不到病人資料。

## 部署（第一次）

需要：Cloudflare 帳號（你的網域已經在上面）、這台電腦裝好 Node.js 22。

設定檔 `wrangler.toml` 放在 **repo 根目錄**，Cloudflare 自動建置的「根目錄」欄位留空即可。
repo 已經連上 Cloudflare Workers Builds 時，合併進 main 就會自動部署；
只要在 Cloudflare 後台 → syncformoen → 設定 → 變數和機密，加一個機密 `ADMIN_TOKEN`（一組長密碼，之後「建立診所」時要用）。

手動部署：

```bash
npx wrangler login                  # 在 repo 根目錄執行，開瀏覽器登入 Cloudflare
npx wrangler secret put ADMIN_TOKEN # 輸入一組長密碼
npx wrangler deploy
```

部署完成後綁網域：到 Cloudflare 後台 → Workers & Pages → `syncformoen`
→ Settings → Domains & Routes → Add → Custom domain，填 `syncformoen.<你的網域>`。
（也可以在根目錄的 `wrangler.toml` 取消 `routes` 那幾行的註解，`wrangler deploy` 會自動綁。）

確認：瀏覽器開 `https://syncformoen.<你的網域>/health`，看到 `{"ok":true}` 就成功了。

Durable Objects 從 2025 年 4 月起免費方案就能使用；
WebSocket 心跳由 Cloudflare 直接回覆，不會叫醒 Durable Object。

## 測試

```bash
npm test             # 核心邏輯單元測試
npm run typecheck

# 端對端：先在另一個終端機跑 npm run dev（repo 根目錄的 .dev.vars 要有 ADMIN_TOKEN=dev-admin-token）
RELAY_URL=http://127.0.0.1:8787 ADMIN_TOKEN=dev-admin-token npm run test:e2e
```

## 協定

### HTTP

| 方法與路徑 | 驗證 | 送出 | 回覆 |
| --- | --- | --- | --- |
| `GET /health` | 無 | | `{"ok":true}` |
| `POST /api/clinics` | `Bearer <ADMIN_TOKEN>` | `{"deviceName"}` | `{"clinicId","deviceId","token","latestSeq"}` |
| `POST /api/pairing` | `Bearer <電腦憑證>` | `{"lookupId","salt","wrappedKey"}` | `{"ok":true,"expiresInSeconds":600}` |
| `POST /api/pairing/redeem` | 無 | `{"lookupId","deviceName"}` | `{"clinicId","deviceId","token","latestSeq","salt","wrappedKey"}`；碼不存在或過期回 404 |

電腦憑證是 `<clinicId>.<deviceId>.<token>`。中繼站只存 token 的 SHA-256。

**配對**：已加入的電腦產生一組配對碼（例如 `ABCD-EFGH`），在本機用 PBKDF2 從配對碼算出
`lookupId`，並用配對碼加密診所金鑰得到 `wrappedKey`，只把這兩樣送上來。
新電腦輸入同一組碼，算出同一個 `lookupId` 取回 `wrappedKey`，在本機解開診所金鑰。
配對碼 10 分鐘過期、只能用一次；中繼站始終拿不到診所金鑰。

### WebSocket `GET /ws`（標頭 `Authorization: Bearer <電腦憑證>`）

瀏覽器（網頁版）不能帶標頭，改用子協定：`new WebSocket(url, ["syncformoen", "cred.<電腦憑證>"])`，
中繼站回應 `Sec-WebSocket-Protocol: syncformoen`。

| 方向 | 訊息 | 說明 |
| --- | --- | --- |
| 電腦 → | `{"t":"hello","lastSeq":N}` | 連上後第一句。中繼站回 `welcome`，再補送 N 之後的所有通知 |
| ← 中繼站 | `{"t":"welcome","deviceId","latestSeq"}` | |
| 電腦 → | `{"t":"pub","id":"<uuid>","kind":"appt","body":"<密文>"}` | 送出通知。同一個 id 重送不會變成兩則 |
| ← 中繼站 | `{"t":"puback","id","seq"}` | 已收下；電腦此時才可從待送匣刪除 |
| ← 中繼站 | `{"t":"msg","seq","id","kind","from","ts","body"}` | 推給所有電腦（包含送出的那台） |
| 電腦 → | `{"t":"ack","seq":N}` | N（含）以前都收到了 |
| 電腦 → | `{"t":"roster","body":"<密文>"}` | 這台讀到的掛號名單（最長 512 KB）。中繼站每台只留最新一份、最多一天，不佔流水號 |
| ← 中繼站 | `{"t":"roster","from","ts","body"}` | 其他電腦的名單：有人更新時即時推送；`hello` 補送完通知後，也會送一次每台最新的一份 |
| 電腦 → | `{"t":"ping"}` | 回 `{"t":"pong"}`；建議每 20 秒一次，45 秒沒回應就重連 |
| ← 中繼站 | `{"t":"error","code"}` | 例如 `bad_id`、`bad_kind`、`bad_body`、`bad_seq` |

### 保存規則

- 所有未撤銷的電腦都 `ack` 過的通知立即刪除。
- 沒人收的通知最多保留 7 天。
- 新加入的電腦從加入當下的流水號開始收，不會收到以前的通知。
- 單則 `body` 最長 64 KB。
