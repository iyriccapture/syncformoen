# 連動軟體 病人名單（Cent 擴充功能）

改寫自 ClinicOffline 的 Cent 擴充功能（交接包 v0.9.54）。讀樂晴掛號系統（各診所內網位址不同，只在 192.168.x、10.x、172.16–31.x、localhost 動作）
`tbody#main_tb_register` 今天的列，只取 `data-cusname`、`data-cusno`、`data-cusbirthday`、`data-doctor`、`data-ddate`，
和看診時間那一格 `td[data-name="sch_time"]` 的文字（例如 `13:30 30`：13:30、30 分鐘），
經 Native Messaging（主機 `tw.syncformoen.roster`，就是 `SyncForMoen.exe` 本身）和具名管道交給執行中的連動軟體，做「病人姓名」的選單。

- Manifest V2、ES2017：Cent 是 Chromium 67。
- 權限只有 `nativeMessaging`，不上網、不存檔；狀態只在背景頁記憶體。
- ID 由 `manifest.json` 的 `key` 固定為 `hjlkdfgmmjgmkofjjeocglalcdojimfa`（私鑰產生後就丟掉）。
  改 key 要一起改 `EXTENSION_ID.txt` 和 `RosterProtocol.ExtensionId`，`ExtensionTests` 會擋。
- 訊框：4 位元組 little-endian 長度 + UTF-8 JSON。請求 `{"v":1,"date":"yyyy-MM-dd","rows":[{"name","no","birthday","doctor","time","minutes"}]}`，
  回覆 `{"status":"accepted|notRunning|rejected","rows":n,"message":"…"}`。
- 檔案會嵌進 `SyncForMoen.exe`，程式啟動時解到 `%LOCALAPPDATA%\SyncForMoen\cent-extension`，並寫 HKCU 的
  `Software\Google\Chrome\NativeMessagingHosts\tw.syncformoen.roster` 與 `Software\Chromium\…` 兩把機碼。
- 任何檔案有改，要升 `manifest.json` 的 version，並在 Cent 按「重新載入」、名單頁按 F5。
