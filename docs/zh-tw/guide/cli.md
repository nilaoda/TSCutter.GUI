# 命令列工具

`tscutter` 是獨立的命令列程式，與桌面端共用媒體處理引擎。適合在終端、指令碼和批次處理中查看媒體資訊、檢查或修復 TS、剪輯、轉碼和混流，也能讀取桌面端儲存的 `.tscut` 專案和 `.tscutpoints` 剪輯點檔案，還可以作為 MCP 服務供 AI 助理使用。

## 下載與執行

CLI 與桌面端分別打包。在 [GitHub Releases](https://github.com/nilaoda/TSCutter.GUI/releases/latest) 中選擇以 `TSCutter.CLI_` 開頭的 ZIP，依系統和處理器架構下載：

| 系統 | 平台識別碼 | 說明 |
| --- | --- | --- |
| Windows | `win-x64`、`win-arm64` | 執行 `tscutter.exe` |
| macOS | `osx-arm64`、`osx-x64` | Apple 晶片選 Arm64，Intel 選 x64；需要 macOS 14 或更新版本 |
| Linux | `linux-x64`、`linux-arm64` | 全靜態程式，相容 glibc 和 musl 系統，無需另選 musl 包 |

官方 CLI 包已內建 FFmpeg，無需另裝 FFmpeg 或 .NET。x64 的處理器需求見 [快速開始](./getting-started)。升級時取代可執行檔即可。

::: info 發布頁還沒有 CLI 包？
CLI 由新增的建置流程提供，較早的 Release 可能只有桌面包。可以查看 [Build and Release](https://github.com/nilaoda/TSCutter.GUI/actions/workflows/build-desktop.yml) 中以 `build_target=cli` 或 `both` 執行的建置；建置完成後，從 Artifacts 下載 `TSCutter.CLI_<平台>` 構件。構件保留 7 天，下載需要登入 GitHub。

Actions 下載的 ZIP 內還有一個發布包 ZIP，需再解壓縮一層。最終目錄包含 `tscutter`（Windows 為 `tscutter.exe`）和 `THIRD_PARTY_NOTICES.txt`。
:::

在解壓縮後的目錄中執行：

::: code-group

```powershell [Windows PowerShell]
.\tscutter.exe --help
.\tscutter.exe --version
```

```sh [macOS / Linux]
./tscutter --help
./tscutter --version
```

:::

macOS 和 Linux 建議用 `unzip` 解壓縮以保留執行權限。下文範例假定已將程式所在目錄加入 `PATH`；未加入時，將 `tscutter` 換成上面對應系統的寫法。帶空格的檔案路徑需要加引號。

## 先查看，再處理

```sh
tscutter probe recording.ts --programs
tscutter mediainfo recording.mkv
tscutter audio recording.ts
tscutter check recording.ts
```

- `probe` 查看軌道摘要；`--programs` 列出 TS 的節目號和 PID。
- `mediainfo` 輸出與桌面端媒體資訊視窗共用的詳細報告，包括 HDR、色彩，以及掃描方式、圖場順序等交錯資訊；加 `--format json` 時以結構化欄位輸出。
- `audio` 分析靜音軌、Dolby E 和可合併的立體聲音軌。
- `check` 檢查傳輸流，列出全部錯誤和警告；PCR、PTS、DTS 跳變會寫明跳了多少秒，結論和錯誤數在列表之後。發現錯誤時結束代碼為 `4`，可供指令碼判斷。

## 擷取畫面

```sh
tscutter snapshot recording.ts -o cover.png
tscutter snapshot recording.ts -o frame.jpg --at 00:12:30.500
tscutter snapshot recording.ts -o shots --count 12 --width 640
tscutter snapshot recording.ts -o shots --every 60 --keyframe
```

`snapshot` 將畫面儲存為 PNG 或 JPG，與桌面端截圖相同：HDR 和杜比視界畫面對映為 SDR，非方形像素校正為方形像素。時間與 `cut --range` 相同，`--at` 也可寫成 `時:分:秒.毫秒`，可重複給出；不給時擷取第一個影格。`--count` 平均擷取若干張，`--every` 每隔若干秒擷取一張，`--keyframe` 只取關鍵影格。擷取多張時 `-o` 是資料夾，圖片依「來源名_時.分.秒.毫秒」命名。

## 剪輯與匯出

### 按時間剪輯

```sh
tscutter cut recording.ts -o highlights.ts --range 10:20 --range 35:40
tscutter cut recording.ts -o no-ads.ts --range 10:20 --range 35:40 --remove
tscutter cut recording.ts -o clip.mkv --range 10.5:20.5 --frame-accurate
```

`--range 起點:終點` 使用相對所選影片開頭的秒數，支援小數；`35:` 表示到結尾。保留的範圍包含終點顯示的畫面，與桌面端的出點相同，照桌面端顯示的時間填寫終點即選中那一格。可重複提供多個範圍，輸出依來源檔案中的順序排列。加 `--remove` 時去掉這些範圍，保留其餘內容；刪除範圍終點上的畫面仍保留。

預設按關鍵影格對齊切點，不重新編碼音訊或視訊，因此實際範圍可能超出填寫的時間。加 `--frame-accurate` 後按顯示時間精確選擇畫面，只重新編碼切口附近的視訊。兩種方式分別對應桌面端的 [關鍵影格剪輯](./editing) 和 [智慧剪輯](./smart-cut)。

各種來源都可以設定[軌道語言](./editing#軌道語言)：音軌用 `--audio-language 軌道=代碼`，字幕軌用 `--subtitle-language 軌道=代碼`，多條軌道就重複給出：

```sh
tscutter cut recording.ts -o clip.ts --range 10:20 --audio-language 0x0101=yue --audio-language 0x0102=cmn
tscutter cut recording.ts -o clip.ts --range 10:20 --subtitle-language 0x0104=chi
```

TS、M2TS 來源的軌道寫 PID，MP4、MKV 等來源寫串流序號，`tscutter probe` 都會列出。沒有給出的軌道維持原來的語言。

TS 來源還可按節目篩選、排除音軌或調整音訊延遲，例如：

```sh
tscutter cut recording.ts -o clip.ts --range 10:20 --program 1 --audio-delay-ms 120
```

節目號以 `probe --programs` 的結果為準。正的音訊延遲表示聲音延後；`--exclude-pid`、Dolby E 轉碼及三條立體聲音軌合併等選項見完整參考。

### 使用桌面端專案和剪輯點

```sh
tscutter cut recording.ts -o clips.ts --points recording.tscutpoints
tscutter export editing.tscut -o clips.ts
tscutter export night.tscut --by-name --output-dir episodes
tscutter export night.tscut --by-name --clip all --output-dir episodes
tscutter export editing.tscut --queue --output-dir exports
```

`cut --points` 使用剪輯點檔案，`export -o` 合併匯出專案中勾選的片段，`export --separate` 把它們各寫成一個檔案，`export --by-name` 把其中同名的合併為一個以名稱命名的檔案，適合按集匯出，`export --queue` 依序執行已儲存的匯出佇列。剪輯點和專案直接採用檔案儲存的剪輯模式，佇列中每項使用各自儲存的模式。`--frame-accurate` 只用於手動指定的 `cut --range`，不能用於 `export`，也不能與 `--points` 同用。匯出不會修改專案或剪輯點檔案。

預設只匯出專案中勾選的片段，與桌面端相同。要另行選擇時，用 `--clip` 指定 `tscutter project` 列出的序號（`3`、`1,3` 或 `2-5`），用 `--clip all` 選擇全部片段，或用 `--name` 按名稱選擇；沒有勾選的片段也可以這樣匯出。

`cut` 和 `export -o` 的輸出格式由副檔名決定：TS 來源可以寫成原來的 TS／M2TS（188 位元組的 TS 也可以用 `.tp` 或 `.trp`），或 `.mp4`、`.mkv`；MP4、MOV、MKV、WebM 等來源可以寫成 `.mp4`、`.mov`、`.m4v`、`.mkv` 或 `.webm`，但所選格式須能放下來源的軌道；也可以寫成 `.ts`，TS 放不下的軌道不輸出，並在標準錯誤中列出，詳見[輸出格式](./editing#mp4、mkv-等換成-ts)。`export --by-name` 使用專案中儲存的輸出格式；沒有儲存時與來源格式相同，例如 MOV 來源寫成 `.mov`，只有 MP4 或 MKV 放得下全部軌道時改用它們。

來源為 DVD 或藍光的專案（ISO 映象或光碟資料夾）同樣可以用 `project` 檢視、用 `export` 匯出，`-o` 的副檔名須與專案儲存的輸出格式相同。其他命令不直接讀取光碟，請先在桌面端開啟標題並儲存專案。

### 片段開頭缺少節目表

寫出 TS 或 M2TS 時，`cut` 和 `export` 與桌面端匯出一樣，檢查片段開頭附近有沒有完整的節目表（PAT/PMT）。缺少時預設將切點附近的節目表補到開頭；補不了就只匯出目前節目並重建節目表，都不行時原樣寫出，並在標準錯誤中說明採用了哪種處理。節目表完整的片段照常原樣寫出，不做多餘處理。也可以用 `--missing-tables` 指定：`keep` 原樣寫出，`supplement` 補充節目表，`current-program` 只匯出目前節目，`stop` 不寫出檔案（結束代碼 `3`）。這些處理都不重新編碼。TS 來源寫成 MP4 或 MKV 時，能找到的節目表會自動用於識別軌道，不需要指定。

## 轉碼

`transcode` 把影片重新編碼為 HEVC（預設）、H.264 或 AV1，輸出 MP4、MKV 或 TS，與桌面版的[轉碼台](./transcoder)相同。

```sh
tscutter transcode recording.ts -o movie.mkv
tscutter transcode recording.ts -o movie.mp4 --codec h264 --bitrate 6000 --two-pass
tscutter transcode recording.ts -o clip.mkv --range 60:300 --height 1080
```

`--range`、`--remove` 和 `--points` 的寫法與 `cut` 相同，起訖始終精確到畫面。預設依次嘗試可用的顯示卡，都不行時用軟體編碼；用 `--encoder` 可以指定。Linux 命令列版只有軟體編碼，要用顯示卡請使用桌面版。畫質、音訊和軌道等選項見完整參考。

## 常用 TS 處理與混流

```sh
tscutter filter recording.ts -o program.ts --program 1
tscutter concat part1.ts part2.ts -o full.ts
tscutter remux -i recording.ts -o recording.mkv
tscutter timeline recording.ts --analyze-only
tscutter repair damaged.ts --donor backup.ts --analyze-only
```

| 命令 | 用途 |
| --- | --- |
| `filter` | 從整份錄製中寫出指定節目或 PID |
| `concat` | 依參數順序拼接完整的 188 位元組 TS 檔案，可選重疊比對與接續 CC |
| `remux` | 選擇一個或多個來源的軌道，混流為新容器 |
| `timeline` | 分析或修復單份 188 位元組 TS 的時間軸 |
| `repair` | 用同一節目的其他錄製修復 188 位元組 TS，可選合併覆蓋範圍 |
| `extract`、`edit` | 提取原始 ES，或編輯 TS 的節目、PID、語言等資訊；`edit --detect-codecs` 檢查編碼宣告，`--fix-codecs` 依偵測結果修正 |
| `copy-range`、`merge` | 按位元組複製區間，或合併同一 TS 檔案內的多個區間 |

`remux` 的每個來源都用 `-i` 指定。多來源寫出時，使用 `--track 來源:串流` 選擇軌道；串流索引來自 `probe`。**串流索引與 TS PID 不同**，`extract --pid`、`filter --keep-pid` 等選項使用 PID。各命令支援的封包格式和參數見命令說明。

`--analyze-only` 只分析，不產生媒體檔案。確認方案後，`timeline` 或 `repair` 可改用 `-o fixed.ts` 寫出結果。

錄製中途換過伺服器、時長顯示不對的錄影，可以用 `timeline` 修復。往前跳超過 10 秒又沒有回來的地方可能是缺了內容，不作修正，在分析報告末尾單獨列出（JSON 中為 `kept_gaps`）。處理規則與桌面端相同，見[修復時長異常的錄影](./ts-tools#修復時長異常的錄影)。

### 修復並合併錄製範圍

`repair` 預設只輸出參考來源範圍。加上 `--extend`，可在修復丟包的同時補入輔助來源中可用的片頭和片尾：

```sh
tscutter repair live.ts --donor replay.ts --extend --analyze-only
tscutter repair live.ts --donor replay.ts --extend -o combined.ts
```

`live.ts` 是參考來源，可以重複使用 `--donor` 指定更多錄製。來源之間需要有可驗證的相同媒體內容；輸出保留參考來源的軌道、PID 和音畫偏移。報告會列出覆蓋區間、新增時長、未採用的擴展及未覆蓋區間。接縫無法安全確認時不會強行合併，未覆蓋區間保留原始時間間隔。桌面端的對應入口見 [TS 工具](./ts-tools#多來源修復與合併覆蓋範圍)。

## 指令碼輸出與結束代碼

```sh
tscutter probe recording.ts --format json > probe.json
tscutter check recording.ts --format json > check.json
tscutter --lang zh-TW cut --help
```

預設輸出本地化文字；`--format json` 輸出結構化結果，鍵名不隨語言變化。支援 `en-US`、`zh-CN`、`zh-TW`；診斷和進度寫到標準錯誤，便於單獨儲存標準輸出。`--color never` 關閉彩色輸出，標準錯誤重新導向時不顯示進度列。讀取片段之前的字幕較慢時，剩餘時間的位置會顯示說明。

由其他程式呼叫時，`--progress plain` 或 `--progress json` 把進度寫成逐行文字或 JSON，`--progress-output` 把進度寫到檔案或具名管道，`--progress never` 不輸出進度；也可以用環境變數 `TSCUTTER_PROGRESS` 設定預設方式。

| 結束代碼 | 含義 |
| --- | --- |
| `0` | 成功 |
| `1` | 參數錯誤 |
| `2` | 檔案錯誤 |
| `3` | 輸入或範圍無效，或修復無法改善 |
| `4` | TS 檢查發現錯誤 |
| `5` | FFmpeg 執行庫無法使用 |
| `130` | 已取消 |

按 Ctrl+C、收到 SIGTERM 或 SIGHUP（終端機關閉）時都會取消目前的命令，清理後以 `130` 結束；再次傳送則立即結束程序。

來源媒體保持原樣，結果寫入新檔案。預設拒絕覆寫已有目標；需要取代時明確加上 `--overwrite`，失敗時舊檔案可能已被刪除。失敗或取消時，如果無法安全確認並刪除本次輸出，會保留檔案並提示具體路徑。

## 搭配 AI 助理（MCP）

`tscutter mcp` 作為 MCP（Model Context Protocol）服務執行，讓支援 MCP 的 AI 助理查看錄影畫面、找出節目與插播的邊界，寫出剪輯點檔案或專案，也可以匯出。服務由用戶端作為子程序啟動，例如在 Claude Code 中：

```sh
claude mcp add tscutter -- tscutter mcp
```

其他用戶端在設定中把命令設為 `tscutter`（或它的完整路徑）、參數設為 `mcp`。AI 助理無法自行啟動程式時，可以透過 HTTP 連線桌面版的 MCP 服務（見下文）；在另一台電腦上時，可以連線[遠端剪輯](./remote)服務的 `/mcp`。

| 工具 | 作用 |
| --- | --- |
| `media_info` | 時長、視訊格式、剪輯精度、各軌道能否解碼；TS 錄影另附頻道名稱和 EPG 節目表 |
| `contact_sheet` | 在一段時間內取若干畫面拼成網格圖，標出時間和幾乎全黑的畫面 |
| `frames_around` | 某一時刻前後的連續畫面或關鍵影格，用於確定切點 |
| `black_frames` | 逐格列出一段時間內的黑畫面，作為候選邊界 |
| `audio_waveform` | 一條音軌的電平波形圖和安靜片段 |
| `write_clip_points`、`write_project` | 把要保留的片段寫成剪輯點檔案或專案，並附上每個邊界前後畫面的核對圖；沒有把握的片段可以留在專案中而不勾選，專案還可以儲存音訊延遲 |
| `read_project` | 列出專案的來源、模式、音訊延遲和片段，與 `project` 相同 |
| `export` | 依剪輯點檔案或專案匯出影片，與 `cut --points`、`export` 相同；專案預設匯出勾選的片段，也可以指定片段或選擇全部，每個片段或每個名稱各匯出一個檔案；可以設定音訊延遲 |
| `list_files` | 列出一個資料夾中的子資料夾和檔案，協助助理找到錄影 |

AI 給出的邊界只是建議，寫出的片段都標為「起訖尚未核對」。在桌面端開啟專案，或用 **檔案 → 匯入剪輯點…** 匯入剪輯點，逐段核對後再匯出。不能智慧剪輯的檔案只在關鍵影格處剪。工具不覆寫已有檔案，除非呼叫時要求覆寫；取消匯出會刪除寫了一半的檔案。

影音不同步時，告訴助理聲音要延後或提前多少毫秒即可：它可以在匯出時調整[音訊延遲](./playback#音訊延遲)，也可以把延遲存進專案，在桌面版開啟後依此預覽。助理不能判斷影音是否同步；不確定數值時，讓它先匯出一小段試聽。

### 桌面版的 MCP 服務

在 **MCP → 本機 MCP 服務…** 中按下 **啟動服務** 後，會透過 HTTP 提供同樣的工具，預設位址為 `http://127.0.0.1:5361/mcp`，也可以變更連接埠或 **允許區域網路存取**。服務會執行到手動停止或結束 TSCutter，下次開啟時需要再次啟動；連接埠和區域網路設定在啟動時生效，執行期間無法修改。用戶端以存取權杖連線：第一次啟動時自動產生權杖，只會顯示這一次，同時提供用戶端設定範例；本機的所有用戶端共用這一個權杖。例如在 Claude Code 中：

```sh
claude mcp add --transport http tscutter http://127.0.0.1:5361/mcp --header "Authorization: Bearer <權杖>"
```

- 與 `tscutter mcp` 相同，工具能讀寫目前帳戶可以存取的任何檔案。瀏覽器中網頁發出的請求會被拒絕，錯誤的權杖依來源位址限制嘗試次數。
- **重新產生** 權杖後，使用舊權杖的用戶端隨即中斷，正在執行和排隊的呼叫也會停止，這樣停止的匯出不留半成品。關閉 TSCutter 同樣會停止服務和正在執行的呼叫；服務執行時，結束前會先詢問。
- 同時最多執行四個工具呼叫，其餘排隊；排隊的呼叫會傳送進度通知，用戶端不會因為等候而放棄呼叫。
- 區域網路存取時，權杖以 HTTP 明文傳輸。AI 助理在同一台電腦上、能自行啟動程式時，直接使用 `tscutter mcp` 即可，不需要開啟 TSCutter，也不需要權杖。

## 完整參考

- `tscutter --help`：依用途分組的命令清單。
- `tscutter help <命令>` 或 `tscutter <命令> --help`：該命令的參數和範例。
- [完整 CLI 中文參考（簡體）](https://github.com/nilaoda/TSCutter.GUI/blob/main/docs/CLI_CN.md)：全部參數、JSON 欄位、音訊重建和各格式的限制。
