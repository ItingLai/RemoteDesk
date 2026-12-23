# RemoteDesk

**極致流暢、免註冊零帳號的 Windows 10/11 原生 P2P 遠端桌面控制系統**（.NET 9 + WinForms + Direct3D 11 / DXGI + Media Foundation + WASAPI / Opus）

RemoteDesk 採用 **「LAN 區網 TCP 直連 ＋ WAN 純 P2P IPv4 UDP 穿透」** 雙模自動路由架構：輸入對方 9 位數裝置 ID 即可自動判斷同區網高速直連或跨外網 P2P 穿透，所有桌面畫面、系統音效與鍵鼠輸入均於控制端與被控端之間以 **AES-256-GCM 端對端加密**點對點直傳，絕不經第三方伺服器中繼。

> **官方網站（Official Website）**：[https://remotedesk.ink](https://remotedesk.ink)
>
> **最新版本下載**：前往 [GitHub Releases](https://github.com/ItingLai/RemoteDesk/releases/latest) 下載 **`RemoteDeskSetup.exe`**（推薦，自動安裝 .NET 9 Desktop Runtime）或 **`RemoteDesk.msi`**。

---

## 核心特色

- **LAN / WAN 雙模自動切換**：同區域網路透過 UDP 廣播探測並嚴格校驗遠端 `HostId`（防私網撞號）建立高速 TCP 直連；跨外網時經由中央 Signaling 協助多網卡 STUN / ICE 雙向打洞（支援 Multi-WAN / CGNAT `prflx` 穿透），畫面與操作 100% 端對端直連。
- **硬體編解碼＋零配置 60 FPS 串流管線**：整合 DXGI Desktop Duplication、Media Foundation 硬體視訊編解碼、LZ4 零配置壓縮、SIMD 解碼、雙階段增量 `MoveRectangle` 與 Direct3D SwapChain 繪製，徹底解除 UI 執行緒阻塞。
- **低延遲遠端系統音效串流（WASAPI + Opus）**：以 WASAPI Loopback 擷取被控端系統音訊，透過 48 kHz 立體聲 Opus（20 ms 幀長、支援 `48k 省流`／`64k 平衡`／`96k 高清` 即時切換）、400 ms 靜音閘門、In-Band FEC + PLC 封包遺失補償與自適應 Jitter Buffer 傳輸；外網採獨立加密 UDP 資料報（`TypeAudioDatagram` + 防重放）避免阻塞影像與操控，內建深色現代化彈出音量滑桿與音質切換面板。
- **雙通道優先排程與長時穩定 P2P**：`ReliableUdpStream` 與 `SecureChannel` 實作控制通道／影像通道／音訊通道隔離、選擇性確認（SACK）、RFC 6298 SRTT/RTO 估算與 Token Bucket 節流；高畫質滿載或 1%–3% 掉包環境下鍵鼠操控依然跟手，`P2PPathMonitor` 支援網卡斷線無縫路徑切換與長時不中斷監控（Signaling 協調票證過期不中斷健康直連通道）。
- **免帳號公私鑰身分與端對端加密**：無須註冊 Email 或雲端帳號；首次啟動以 Windows **DPAPI** 保護本機 **ECDSA P-256** 裝置金鑰，每次連線以 **ECDH P-256 + HKDF + AES-256-GCM** 動態協商獨立會話金鑰，並提供 **6 位數安全確認碼（SAS）** 供雙方口頭核對以防範中間人攻擊（MITM）。
- **專為 Windows 10/11 深度打造**：完整支援繁體中文／日文輸入法（IME）狀態與候選字游標位置同步、多螢幕一鍵切換、全螢幕、雙向剪貼簿同步、熱鍵穿透（`Alt+Tab`、`Win` 鍵）、無人值守總開關、可信裝置管理、管理員權限重新啟動（操作 UAC 視窗）與多實例 `--profile` 隔離。
- **自動版本相容檢查**：內建伺服器版本政策檢查（`GET /api/version` 與 `HTTP 426 Upgrade Required`），新版本發布或遇重大協定更新時主動顯示安全更新提醒視窗並提供經 HTTPS 驗證的官方下載連結。

---

## v2.1.0 效能與穩定度實測對比

於相同 Windows 11 / .NET 9 Release 基準套件與真實管線下量測（`v2.0.2` 重構前 vs `v2.1.0` 重構後）：

| 測試情境 | 關鍵指標 | v2.0.2（重構前） | v2.1.0（重構後） | 改善幅度 |
|---|---|---:|---:|---:|
| **LAN 1080p60 全動態畫面** | 解碼／繪製 FPS | 37.22 FPS | **59.79 FPS** | **+60.6%** |
| **LAN 1080p60 畫面端對端** | E2E P50 延遲 | 60.82 ms | **19.99 ms** | **-67.1%** |
| **LAN 1080p60 每幀記憶體** | 託管配置 / GC 次數 | 3,050 KB (87 GC) | **23.4 KB (0 GC)** | **-99.2% (0 GC)** |
| **LAN 靜止閒置畫面** | 單核 CPU 使用率 | 2.60% | **0.52%** | **-80.0%** |
| **WAN 20 Mbps / 30ms RTT 1080p60** | 解碼 FPS | 7.28 FPS | **31.20 FPS** | **+328.6% (4.3×)** |
| **WAN 10 Mbps / 50ms / 1% 掉包** | 1080p60 FPS | 2.99 FPS | **13.62 FPS** | **+355.5% (4.55×)** |
| **滿載串流下 MouseMove** | P95 / Max 尾端延遲 | 224.6 / 262.5 ms | **50.0 / 54.2 ms** | **-77.7% / -79.4%** |
| **滿載串流下 KeyEvent** | P95 延遲（RTO 逾時） | 234.0 ms (8 RTO) | **50.4 ms (0 RTO)** | **-78.5% (0 逾時)** |
| **Host ↔ Viewer 心跳監控** | P95 RTT | 366.0 ms | **37.0 ms** | **-89.9%** |
| **3% 掉包 + 12ms 抖動** | 持續解碼 FPS | 22.35 FPS | **32.71 FPS** | **+46.4% (0 失步)** |
| **網卡中斷無縫路徑切換** | 切換完成 P95 耗時 | 206.04 ms | **157.26 ms** | **-23.7% (100% 復原)** |

---

## 安裝與快速上手

### 下載安裝包（推薦）

請至 [GitHub Releases](https://github.com/ItingLai/RemoteDesk/releases/latest) 選擇適合您的 Windows (x64) 安裝檔（支援從舊版直接覆蓋升級，原裝置 ID 與設定完整保留）：

| 安裝檔 | 適用對象 | 說明 |
|---|---|---|
| **`RemoteDeskSetup.exe`**（推薦） | 一般個人與初次安裝者 | WiX Burn 引導安裝程式，會自動偵測並從微軟官方下載補齊 **.NET 9 Desktop Runtime (x64)** |
| **`RemoteDesk.msi`** | 已有 .NET 9 環境或企業派送 | 標準 Windows Installer 輕量封裝，支援靜默安裝（`msiexec /i RemoteDesk.msi /qn`） |

### 系統需求

- **作業系統**：Windows 10 / Windows 11（64 位元 x64）
- **執行環境**：Microsoft .NET 9 Desktop Runtime (x64)（`RemoteDeskSetup.exe` 會自動安裝）
- **顯示介面**：建議支援 Direct3D 11 / DXGI 硬體加速（無硬體支援時自動降級至 GDI 相容擷取）

### 常用連線方式

1. **即時協助（免密碼）**：輸入對方 9 位數裝置 ID 發起連線 → 雙方畫面會同時顯示本次臨時金鑰衍生的 **6 位數安全確認碼** → 口頭核對一致後由被控端按下「接受」（無須手動輸入確認碼）。
2. **無人值守存取**：於被控端「設定」開啟 **「啟用無人值守存取模式」**，即可使用「可信裝置名單」或「固定連線密碼（PBKDF2-SHA256 挑戰-回應驗證）」自動核准接入；關閉總開關時立即停用所有免確認存取。
3. **操作 UAC 權限視窗**：於被控端主畫面點選「以系統管理員重新啟動」，即可順暢控制工作管理員與 Windows UAC 管理員視窗。

---

## 從原始碼建置與開發

### 1. 編譯與執行測試

需要安裝 [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)（Windows x64）：

```powershell
# 還原並以 Release 模式建置完整方案
dotnet build RemoteDesk.sln -c Release

# 執行自動化單元與回歸測試
dotnet test RemoteDesk.sln -c Release

# 直接啟動應用程式
dotnet run --project src/RemoteDesk/RemoteDesk.csproj -c Release
```

### 2. 產出 Windows 安裝包（`.msi` 與 `Setup.exe`）

需預先安裝 WiX Toolset v4+（含 `WixToolset.UI.wixext` 與 `WixToolset.Util.wixext`），執行腳本後將自動發布 `RemoteDesk.exe` 並於 `dist/` 產出 `RemoteDesk.msi` 與 `RemoteDeskSetup.exe`：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\installer\build-installer.ps1
```

### 3. 命令列引數（CLI Arguments）

```text
--connect <ID/IP>    啟動後自動嘗試連線至指定 9 位數裝置 ID 或區網 IP(:Port)
--profile <名稱>     使用獨立設定檔目錄 (DataDirectory) 與單實例鎖，便於多實例分開配置
--port <連接埠>      指定本機 TCP 監聽連接埠（預設 21119）
--help, -h           顯示命令列使用說明對話框
```

---

## 安全架構說明

1. **端對端加密（E2EE）**：連線握手採 **ECDH P-256** 臨時密鑰交換並以 **HKDF-SHA256** 衍生獨立雙向金鑰（控制通道、影像通道與音訊通道各自獨立金鑰），所有影格、音訊封包與輸入指令皆以 **AES-256-GCM**（12-byte Nonce + 16-byte Tag）認證加密並防範重放攻擊。
2. **6 位數安全確認碼（SAS）**：由雙方會話握手轉錄（Transcript）雜湊衍生，確保連線未被中間人替換公鑰；關閉工作階段即銷毀臨時金鑰。
3. **本機身分與憑據保護**：裝置 ECDSA P-256 私鑰與本機設定受 Windows **DPAPI (`ProtectedData`)** 綁定保護；無人值守固定密碼以隨機鹽值 + **PBKDF2-SHA256** 儲存並採挑戰-回應驗證，絕不明文傳輸。
4. **DNS 防污染**：`SignalingClient` 內建系統 DNS 與 Cloudflare DoH（`1.1.1.1` / `1.0.0.1`）雙路徑防 DNS Sinkhole 機制，並全程強制 HTTPS / WSS TLS 驗證。

---

## 專案結構

```text
RemoteDesk/
├── RemoteDesk.sln                  # .NET 9 方案檔
├── installer/                      # WiX Toolset v4 安裝封裝定義與自動化腳本
│   ├── Bundle.wxs                  # Burn Bootstrapper（自動偵測並補齊 .NET 9 Desktop Runtime）
│   ├── Package.wxs                 # MSI 安裝元件、檔案關聯與捷徑定義
│   └── build-installer.ps1         # Release 發布與 MSI / Setup.exe 建置腳本
├── src/
│   ├── RemoteDesk/                 # 主程式（.NET 9 WinForms, x64）
│   │   ├── Audio/                  # WASAPI Loopback 擷取／播放、Opus 編解碼、重取樣與自適應 Jitter Buffer
│   │   ├── Common/                 # 設定、協定、SecureChannel、Lz4Codec、MfVideoCodec、裝置身分與自適應解析度
│   │   ├── Controls/               # 深色主題自繪卡片、現代化音量滑桿彈出面板（AudioControlPopup）與向量圖示
│   │   ├── Host/                   # 被控端（DXGI 擷取、FrameEncoder、輸入注入、IME 與存取核准）
│   │   ├── Native/                 # Win32 P/Invoke（Input、IME、DWM / DXGI）
│   │   ├── Net/                    # LAN 探索、SignalingClient (DoH/WSS)、Multi-NIC/STUN、ICE、ReliableUdpStream、P2PPathMonitor
│   │   ├── Viewer/                 # 控制端（DesktopCanvas、FrameDecoder、KeyboardHook、IME 同步）
│   │   ├── MainForm.cs             # 主介面、在線狀態、系統匣與版本更新提醒視窗
│   │   ├── ConnectionHistoryForm.cs# 連線紀錄檢視
│   │   ├── SettingsForm.cs         # 本機設定、無人值守、畫質模式、音訊傳輸、VPN 策略與「關於本機」版本資訊
│   │   └── Program.cs              # 程式進入點與 CLI 參數處理
│   └── RemoteDesk.Installer/       # 獨立圖形化安裝程式引擎專案
└── tests/
    └── RemoteDesk.Tests/           # xUnit 自動化單元與回歸測試（協定、加密、音訊串流、編解碼、雙通道 SACK、ICE 與 UI）
```

---

## 版本更新紀錄

### v2.2.0
- **低延遲系統音效串流模組**：導入 WASAPI Loopback 系統音訊擷取與播放、純託管 Opus（`Concentus` 48 kHz Stereo、20 ms 幀長、In-Band FEC + PLC）、400 ms 靜音閘門（無聲零頻寬消耗）與自適應 Jitter Buffer；外網採用獨立 AES-256-GCM 加密 UDP 資料報（`TypeAudioDatagram` + 防重放視窗）絕不阻塞影像與鍵鼠操作，區網自動相容 TCP 傳輸，並於「設定」新增音訊預設選項（開啟音效、位元率、自動靜音等）。
- **現代化深色音效控制彈出面板**：控制端頂部工具列新增自繪 `AudioControlPopup` 面板，提供流暢音量滑桿（0–100%）、分段膠囊式 Opus 位元率切換（`48k 省流`／`64k 平衡`／`96k 高清`）、啟用／停用與靜音開關及 Windows 11 圓角外觀。
- **修復外網 15 分鐘自動斷線問題**：修正跨外網 P2P 連線於 Signaling 協調工作階段 15 分鐘 TTL 到期時被誤判為對端關閉而強制斷線的問題；健康直連通道現會自動切換為純 P2P 監控持續穩定運作，同時完整保留對端主動結束與伺服器政策強制斷線之即時處理與自訂訊息顯示。

### v2.1.0
- **媒體管線與 60 FPS 流暢度重構**：新增 Media Foundation 硬體視訊編解碼（`MfVideoCodec`）、LZ4 零配置壓縮（`Lz4Codec`）、SIMD 解碼與 Direct3D SwapChain 繪製解耦；LAN 1080p60 達 `59.8 FPS`（0 GC、E2E P50 延遲 `-67.1%`），WAN 20M 提升 `4.3×`，閒置 CPU 降低 `80%`。
- **雙通道優先排程與 SACK 可靠 UDP**：控制與影像完全分流，搭配選擇性確認（SACK）與自適應節流，滿載下鍵鼠 P95 尾端延遲大降 `77%–85%`，3% 掉包保持零失步與 `100%` 斷網切換復原。
- **Signaling WSS 即時推播與版本更新提醒**：支援 WSS `/ws/signaling` 即時連線邀請、啟動與連線時自動檢核伺服器 `/api/version` 與 `HTTP 426 Upgrade Required`，並以深色更新提示視窗安全引導前往 GitHub Releases 下載新版。
- **安全性與健壯性加固**：修正 `SwitchPathAsync` 早期取消競態、游標與畫布資源生命週期邊界，並移除原始碼中殘留的開發機絕對路徑。

### v2.0.2
- 修復 Multi-WAN / CGNAT 下外網 P2P `prflx` 候選收斂問題與唯一可用路徑提早逾時問題。
- 新增同內網私網撞號防護（於同網段預探握手驗證遠端 `HostId`）與「設定 → 關於本機」版本顯示。

### v2.0.1
- 統一由「啟用無人值守存取模式」總開關控管固定密碼與可信裝置直連，並修復清除密碼後的過期快取迴圈。

### v2.0.0
- 正式演進為「LAN TCP 直連 ＋ WAN 純 P2P IPv4 UDP 穿透」雙模架構，導入 Multi-NIC / STUN / ICE、Reliable UDP ARQ、路徑監控無縫切換與自適應解析度控制。

---

## 疑難排解

- **跨外網 P2P 連線失敗或耗時過長**：若雙端皆位於嚴格對稱型 NAT（Symmetric NAT）或封鎖對外 UDP 的企業防火牆環境，請確認防火牆放行對外 UDP；若裝有多個 VPN 介面，可於「設定」調整 **VPN 候選介面策略**（自動／排除）。
- **遠端無法點擊系統管理員視窗或 UAC 提示**：因 Windows UIPI 安全限制，請於被控端點選「以系統管理員重新啟動」後再操作。
- **區域網路無法發現裝置**：確認雙端處於同一子網段，且 Windows 防火牆允許 TCP Port `21119`（資料傳輸）及 UDP Port `21118`（區域廣播探索）。
- **如何查看版本號**：於主畫面點選右上角「設定」→「關於本機」即可檢視目前程式版本、裝置 ID 與執行環境資訊。
