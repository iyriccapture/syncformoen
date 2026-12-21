# Windows 電腦端（連動軟體）

右下角常駐的小程式：輸入病人下次預約 → 診所其他電腦跳出通知。

## 同仁怎麼用

**安裝**：執行 `SyncForMoen-Setup-*.exe`（不需要系統管理員權限）。會裝到 `%LOCALAPPDATA%\Programs\SyncForMoen`，
建立開始功能表與桌面捷徑；更新時直接執行新版安裝檔即可，設定和紀錄會保留。
解除安裝：Windows 設定 →「應用程式」→「連動軟體」。安裝檔用 [`installer/SyncForMoen.nsi`](installer/SyncForMoen.nsi)（NSIS）產生：
`makensis -DVERSION=0.1.0 -DEXE=publish/SyncForMoen.exe -DOUT=SyncForMoen-Setup.exe installer/SyncForMoen.nsi`。

1. 執行 `SyncForMoen.exe`。第一次會出現設定畫面。
2. **整間診所的第一台**：選「建立新診所」，填電腦名稱、管理員密碼（部署中繼站時設定的 `ADMIN_TOKEN`）。
3. **其他電腦**：在已設定好的電腦按「加入新電腦」取得配對碼，到新電腦選「加入診所」輸入配對碼（10 分鐘內有效、只能用一次）。
4. 之後每次登入 Windows 會自動啟動。按視窗右上角 X 只會收到右下角，程式繼續收通知；
   要完全結束請在右下角圖示按右鍵 →「結束」。

下次預約可以「指定日期」，也可以選「幾週／幾個月後」：一個數字（例如 3 個月後），或給區段（例如 4-6 週後，第二格填 6）。程式會從今天算出日期（區段就是最早～最晚兩天）一起送出。上面一排快捷鍵（預設 1-4週、4-6週、3個月、6個月）按一下就填好。

時長直接打分鐘數，或按快捷鍵（預設 15分、30分、1小時、不指定）。兩排快捷鍵都可以按「自訂快捷鍵」改，例如 `1-4週, 4-6週, 3個月` 和 `15, 30, 60`，只存在這台電腦。

**複製擴充功能路徑**：主畫面右上角的按鈕會複製這個 Windows 帳號的擴充功能資料夾（`%LOCALAPPDATA%\SyncForMoen\cent-extension\`，例如 `C:\Users\CASH09\AppData\Local\SyncForMoen\cent-extension\`），在 Cent 載入未封裝擴充功能時直接貼上。

主畫面上方是整個軟體共用的**時間線**：日期（◀ ▶、「今天」）加上診次（全部／早診／午診／晚診，午診 13:00 起、晚診 18:00 起）。
左邊的名單和下方的「送出」「收到」兩欄紀錄都跟著時間線換。紀錄保留一年。

收到通知時，螢幕右下角會跳出視窗並發出提示音，**按「知道了」才會消失**，避免不在位子上時錯過。

**只讓櫃檯跳通知**：主畫面右上角的「這台要跳通知」決定這台電腦要不要跳視窗、發聲音，每台各自設定。
沒勾的電腦一樣會收到並記在「收到」那欄，只是不跳、不響。設定畫面也有同一個選項：
「建立新診所」的第一台（通常是櫃檯）預設打勾，「加入診所」的電腦預設不勾。從 1.0.0 更新上來的電腦預設打勾，和舊版一樣，
所以更新後要到診間那幾台把勾拿掉。這個設定存在 `local.db`，重新安裝或更新都會保留。

右下角圖示：綠色＝已連線，灰色＝連線中或離線。斷線時送出的通知會先存起來，網路恢復後自動送出。

## 病人選單（今天的掛號名單）

主畫面左邊直接列出今天的掛號名單，可以用醫師篩選、打字找姓名或病編；點一下就把姓名和病編帶進表單。
「病人姓名」欄打字時也會從名單找人。名單依掛號系統的**看診時間**（`sch_time` 那一格，例如 13:30 30 分）排序並分診次；讀不到看診時間的人，改用第一次出現在名單上的時間。
名單由 Cent 瀏覽器的擴充功能讀取，需要在**有開掛號系統名單頁的那台電腦**做一次設定：

1. 先開過一次連動軟體（它會把擴充功能放到 `%LOCALAPPDATA%\SyncForMoen\cent-extension`，並登記給 Cent 使用）。
2. 打開 Cent → 擴充功能管理頁 → 打開「開發人員模式」→「載入未封裝擴充功能」→ 選上面那個資料夾。
   載入後應顯示「連動軟體 病人名單」，ID `hjlkdfgmmjgmkofjjeocglalcdojimfa`。
3. 到掛號系統的名單頁按 F5。工具列圖示出現綠色 ✓ 表示連動軟體已收到今天的名單。

和 ClinicOffline 的擴充功能可以同時裝，互不影響。不用設定掛號系統的網址：每間診所的樂晴 IP 不同，擴充功能只在診所內網（192.168.x、10.x、172.16–31.x）有 `main_tb_register` 名單表格的頁面動作，外面的網站一律不碰。名單只在記憶體，不存檔，隔天自動清空。
擴充功能原始碼在 [`extension/syncformoen-roster`](../extension/syncformoen-roster)。

## 資料放在哪裡

`%LOCALAPPDATA%\SyncForMoen\`

| 檔案 | 內容 |
| --- | --- |
| `config.json` | 中繼站網址、診所與這台電腦的編號。憑證與診所金鑰用 Windows DPAPI 加密，只有同一個 Windows 帳號解得開 |
| `local.db` | 待送匣、最後收到的流水號、一年內的通知紀錄 |
| `logs\yyyy-MM-dd.log` | 連線狀態紀錄（不含病人資料），保留 30 天，穩定度測試會用到 |

要讓這台電腦重新設定：結束程式後刪掉 `config.json` 再開。

## 開發

需要 .NET 10 SDK。

```bash
cd client
dotnet test        # 單元測試；設了 RELAY_URL、ADMIN_TOKEN 時也跑端對端測試

# 打包單一執行檔（約 50 MB，不用另外安裝 .NET）
dotnet publish src/SyncForMoen.App -c Release -r win-x64 --self-contained \
  -p:PublishSingleFile=true -p:DefaultRelayUrl=https://syncformoen.你的網域 -o publish
```

`DefaultRelayUrl` 會預先填進設定畫面，同仁就不用自己打網址。
GitHub Actions 會用 repo 變數 `RELAY_URL`（Settings → Secrets and variables → Actions → Variables）打包，
在每次執行的 Artifacts 裡下載 `SyncForMoen-win-x64`。

| 專案 | 內容 |
| --- | --- |
| `src/SyncForMoen.Core` | 加密、配對碼、待送匣、和中繼站的連線（不依賴畫面，可單獨測試） |
| `src/SyncForMoen.App` | Avalonia 畫面：設定、主視窗、配對碼、通知視窗、右下角圖示 |
| `tests/SyncForMoen.Tests` | 單元測試與端對端測試 |
