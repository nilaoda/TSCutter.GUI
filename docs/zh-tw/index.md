---
layout: home

hero:
  name: TSCutter.GUI
  text: 跨平台影片剪輯工具
  tagline: 快速的關鍵影格剪下、精確到影格的智慧剪輯，以及轉碼、媒體混流和 MPEG-TS 分析修復。支援 Windows、macOS 和 Linux。
  image:
    src: /logo.svg
    alt: TSCutter.GUI
  actions:
    - theme: brand
      text: 下載最新版
      link: https://github.com/nilaoda/TSCutter.GUI/releases/latest
    - theme: alt
      text: 使用指南
      link: /zh-tw/guide/getting-started
    - theme: alt
      text: GitHub
      link: https://github.com/nilaoda/TSCutter.GUI

features:
  - icon: ✂️
    title: 關鍵影格剪輯
    details: 在相容的關鍵影格處剪下，不重新編碼音影片。普通 TS/M2TS 單段匯出可直接複製原始位元組。
    link: /zh-tw/guide/editing
    linkText: 剪輯與匯出
  - icon: 🎯
    title: 智慧剪輯
    details: 起止點可以落在任意畫面上，只重新編碼切點附近的影片，中間部分直接複製。
    link: /zh-tw/guide/smart-cut
    linkText: 瞭解智慧剪輯
  - icon: 🧹
    title: 刪除模式
    details: 把廣告、片頭片尾標記為要去掉的範圍，其餘內容合併為一個檔案。
    link: /zh-tw/guide/remove-mode
    linkText: 使用刪除模式
  - icon: 💿
    title: DVD 與藍光
    details: 開啟 ISO 或光碟資料夾，選擇標題與播放列表，預覽 VOB/PGS 字幕並匯出片段。
    link: /zh-tw/guide/discs
    linkText: 光碟支援
  - icon: 🎛️
    title: 媒體混流
    details: 選擇軌道、調整順序、修改語言與時間偏移，輸出 MP4、MKV、TS 或 M2TS。
    link: /zh-tw/guide/remux-mux
    linkText: 重封裝與混流
  - icon: 🎞️
    title: 轉碼
    details: 轉為 H.264、HEVC 或 AV1，支援顯示卡加速。整個影片或剪好的片段都可以，正式開始前能先試轉 10 秒。
    link: /zh-tw/guide/transcoder
    linkText: 使用轉碼台
  - icon: 🔍
    title: TS 檢查與修復
    details: 快速檢查、封包檢視器、依 PID 或服務過濾、串流編輯、時間軸修復、多來源修復與二進位合併。
    link: /zh-tw/guide/ts-tools
    linkText: TS 工具
  - icon: 🌐
    title: 遠端剪輯
    details: 支援桌面和無頭部署，用瀏覽器遠端剪輯；多使用者擁有獨立工作區，並按帳號分配資料夾。
    link: /zh-tw/guide/remote
    linkText: 遠端剪輯
  - icon: ⌨️
    title: 命令列工具
    details: 用獨立的 tscutter 在指令碼中檢查、截圖、剪輯、混流和修復媒體，也可匯出桌面端專案，輸出 JSON 供程式讀取。
    link: /zh-tw/guide/cli
    linkText: 命令列快速上手
---

<div class="home-showcase">

<Screenshot name="editor" alt="主剪輯介面：關鍵影格縮圖、音訊波形、章節帶與多個片段" />

</div>
