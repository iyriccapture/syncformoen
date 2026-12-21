# syncformoen 連動軟體

診所電腦之間的即時通知：A 電腦輸入病人下次預約，B 電腦馬上跳出通知。

架構說明：https://claude.ai/artifact/E73hc6SYmgnp7BupSKhjB5

| 資料夾 | 內容 | 狀態 |
| --- | --- | --- |
| `relay/` | Cloudflare 中繼站（Workers＋Durable Objects） | 已完成第一版 |
| `client/` | Windows 電腦端小程式（.NET 10＋Avalonia） | 第一版 |
| `web/` | 網頁版（平板用），和中繼站同一個網址 | 第一版 |
| `extension/` | Cent 擴充功能：讀樂晴掛號名單給電腦端 | 第一版 |

## 網頁版（平板）

平板用瀏覽器打開中繼站網址（例如 `https://syncformoen.nplusndental.com`），
在診所電腦按「加入新電腦」拿配對碼，輸入後就加入同一間診所，可以送出和收到下次預約通知。

- 和電腦端同樣端對端加密：診所金鑰只存在平板裡（不可匯出），中繼站看不到內容。
- 沒有掛號名單：名單只留在開著樂晴名單頁的那台電腦。
- 畫面開著時收到通知會跳出來並發出提示音（第一次要先點一下畫面）。設定裡可開「螢幕保持常亮」。
- 想像 App 一樣使用：iPad 用 Safari「分享 → 加入主畫面」；Android 用 Chrome「加到主畫面」。
- 螢幕關掉或切到別的 App 時瀏覽器可能會斷線；回到畫面會自動重連並補收漏掉的通知。

中繼站的部署與協定見 [relay/README.md](relay/README.md)；電腦端的使用與打包見 [client/README.md](client/README.md)。
