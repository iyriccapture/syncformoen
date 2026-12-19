# syncformoen 連動軟體

診所電腦之間的即時通知：A 電腦輸入病人下次預約，B 電腦馬上跳出通知。

架構說明：https://claude.ai/artifact/E73hc6SYmgnp7BupSKhjB5

| 資料夾 | 內容 | 狀態 |
| --- | --- | --- |
| `relay/` | Cloudflare 中繼站（Workers＋Durable Objects） | 已完成第一版 |
| `client/` | Windows 電腦端小程式（.NET 10＋Avalonia） | 第一版 |

中繼站的部署與協定見 [relay/README.md](relay/README.md)；電腦端的使用與打包見 [client/README.md](client/README.md)。
