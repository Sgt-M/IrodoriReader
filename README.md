# IrodoriReader

棒読みちゃんプロトコル互換の日本語読み上げアプリ。音声合成バックエンドに
**Irodori-TTS-v5-Small**（Aratako氏、MIT＋倫理制限）の公式 OpenAI 互換サーバー
（Irodori-TTS-Server）を使用します。

## 概要

- 棒読みちゃんの **Socket 連携（TCP 50001）** と **HTTP 連携（50080）** を互換実装。
  棒読みちゃん宛てに送る既存プラグイン／スクリプトは、宛先を差し替えるだけでそのまま使える。
- 合成は SSE チャンクストリーミングで随時受信→再生（初発話レイテンシ: 高品質 約1.3秒 / 高速 約0.5秒、RTX 5080 実測）。
- 品質モード2種を切り替え可能（高品質=RF 40ステップ / 高速=MeanFlow 4ステップ）。
- トレイアプリ（ポーズ／再開／スキップ／停止／声色切替）。

## ディレクトリ構成

```
IrodoriReader/
├── server/               Irodori-TTS-Server（公式・MIT）
│   ├── .env              手動起動時の既定設定（ポート8088 / v5-Small / fp32）
│   ├── voices/           参照音声フォルダ（高速モードで固定の声にする場合に置く）
│   ├── server.log        高品質サーバーのログ（アプリ管理起動時は上書き）
│   ├── server-fast.log   高速サーバーのログ（同上）
│   └── server-cpu.log    CPUモードサーバーのログ（同上）
├── app/                  C#（.NET 10 WinForms + NAudio）ソース
│   └── bin/Release/net10.0-windows/
│       ├── IrodoriReader.exe
│       ├── settings.json アプリ設定（exe 同梱）
│       ├── dictionary.json 発音辞書（初回登録時に作成）
│       └── logs/app.log  アプリログ
├── start-app.bat         アプリ起動（未ビルドなら自動ビルド。サーバーも自動起動）
├── start-server.bat      【手動用】TTSサーバー1台を起動: start-server.bat quality|fast
├── stop-server.bat       TTSサーバー（8088/8089）のみ停止
├── stop-all.bat          アプリ＋サーバー全停止
└── README.md
```

## 必要環境

- Windows 10/11、NVIDIA GPU（**同時1台運用で実測 VRAM 約5GB**：高速bf16。高品質fp32は約6.5GB）
- .NET 10 SDK（ビルド用）＋ .NET 10 Desktop Runtime（実行用）
- uv + Python 3.12（サーバー側・初回のみ）
- 初回合成時に HuggingFace からモデル（約5GB）とコーデックを自動ダウンロード

## 起動（サーバーはアプリが自動管理）

**exe 直接起動可**: `app\bin\Release\net10.0-windows\IrodoriReader.exe` をダブルクリック
（デスクトップの「IrodoriReader」ショートカットからも可。タスクバーへのピン留めも可能）。
設定・ログ・サーバーフォルダの検出はすべて exe の場所基準なので、bat は不要です。
`start-app.bat` は「未ビルドなら自動ビルドして起動する」便宜ツール（ソース更新後の再ビルド用）。

- **VRAM節約のため高品質/高速の2インスタンスは常駐しません。** 選択中のモードのサーバーのみを
  アプリが起動・停止します（設定ダイアログの「サーバー管理」で無効化できます）。
- アプリ起動時: 選択モードのサーバーを起動し、モデル読み込み完了（約15秒〜1分）まで待機。
  読み込み中は読み上げがキュー保留されます（ステータスバーに「読み込み中」表示）。
- モード切替（ラジオボタン／設定ダイアログ）: 旧サーバー停止 → 新サーバー起動 → 読み込み待ち。
  他モードのサーバーが外部起動されている場合も停止してVRAMを解放します
  （`StopForeignServerOnSwitch=false` で無効化可）。
- アプリ終了時: アプリが起動したサーバーも停止（`StopServerOnExit`）。
- **手動運用**（`ManageTtsServer=false` にした場合など）: `start-server.bat quality` /
  `start-server.bat fast` で1台だけ起動。後片付けは `stop-server.bat`。

ヘルスチェック: http://127.0.0.1:8088/health （高品質） / http://127.0.0.1:8089/health （高速）

## 使い方

### アプリ UI

- 入力欄に文章を入れて **Ctrl+Enter** または［読み上げ］
- **速度・音量スライダー**: 読み上げの既定値に即反映（TCP/HTTP の speed/volume=-1 受信にも適用）。
  ドラッグすると settings.json に永続化。設定ダイアログの数値欄とも双方向に同期。
- 速度変更はアプリ側で伸縮（設定ダイアログ「サーバー管理」内「読み上げ速度はアプリ側で伸縮する（ピッチ保持・推奨）」・既定ON）:
  合成は常に等速で行い、再生前に WSOLA 法でピッチを保ったまま時間だけ伸縮します。OFF にすると音声側で速度合成します。
  参照音声（サンプル声色）使用時に高速指定だと文末が消える不具合の対策として追加。
- 声色コンボ、高品質/高速/CPU ラジオ、［設定...］、［辞書...］
  （声色コンボの選択は次回起動時に復元されます）
- ステップ数: モード依存の選択肢 — 高品質(RF): 既定(40)/8/12/16/20、高速・CPU(MeanFlow): 既定(4)/2/8/16。
  小さいほど速く低品質、大きいほど高品質で減速。設定はモード別に永続化。
  実測 (RTX 5080): 高品質20ステップ≒40の1.5倍速（初発話793ms vs 1209ms）、高速2ステップ≒4の1.1倍速
- INT8 量子化切替（高品質モードのみ・チェックボックス「INT8 量子化（VRAM削減）」）:
  ON = 公式量子化版 (Aratako/Irodori-TTS-v5-Small-Quantized/int8-weight-only・bf16計算)、OFF = 従来 FP32。
  切替はサーバー即再起動。初回のみ Hugging Face から ~1.4GB を DL します（以降はキャッシュ）。
  実測 (RTX 5080・RF40): VRAM ピーク 6652→3405 MiB (-49%)、初発話 1164→1401ms (+20%)、品質差は僅少。
  高速/CPUモード（MeanFlow）には公式量子化が無いため対象外（グレーアウト）。
- CPU モードのバックエンド選択（設定ダイアログ「CPU モード」グループ）:
  **irodori-cpu worker（既定/推奨）** = C++ ネイティブエンジン（JSONL worker プロセス・serve より安定）。
  実測 (i9-13900KS・4.08秒音声): 合成 ~0.9s (f32) / ~0.44s (int8・AVX-VNNI)・起動 0.5s —
  対 PyTorch サーバー 1.6s/起動20s。スキップ/停止 = cancel プロトコル映射。
  PyTorch サーバー（互換）= 従来 irodori_openai_tts（ポート8090）。
  **モデル選択**（worker バックエンドのみ・catalog 名指定・初回のみ exe 内 curl で自動DL・SHA-256検証・レジューム対応）:
  - MeanFlow v5（既定・標準）: バランス型。steps=FastNumSteps(2/4/8/16)、voice_caption 非対応
  - v5 RF（高品質）: RF モデル。steps=QualityNumSteps(8-40)、voice_caption 対応（voice=none 時）。MeanFlow より低速
  - PDD4（最速）: 4ステップ固定・steps 非受付（送信しない）。voice_caption 対応
  モデルは %LOCALAPPDATA%\IrodoriReader\models\ にキャッシュ（SPEECH_MODEL_DIR）。計算精度: f32（検証済・推奨）/ int8（約2倍速・別テイク級）。
  参照音声プロファイルは .voice.gguf へ自動変換して --add-voice 登録 — voice ファイルは codec エンコーダが
  全モデル共通のため**モデル横断で再利用可**。
  必要ファイル: irodori-cpu.exe + libgcc_s_seh-1.dll + libstdc++-6.dll（exe 隣の irodori-cpu\ フォルダ、
  または設定 CpuWorkerExePath）。
- トレイアイコン右クリック: 開く／ポーズ／再開／スキップ／停止／設定／辞書...／終了
- ウィンドウを閉じるとトレイに最小化（［終了］で完全終了）

### 発音辞書（表記 → 読み）

メイン画面の［辞書...］ボタン（またはトレイメニュー）で管理します。
「ASCII → アスキー」「1234 → いちにさんよん」のように、テキスト内の表記を読み取りに置換してから合成します。

- 変更は操作ごとに exe 同梱の `dictionary.json` へ保存され、**後続の読み上げに即反映**（TCP/HTTP/UI/プレビュー共通）
- マッチング: 部分文字列の置換、**長いエントリを優先**（「東京」「東京都」が両方あれば「東京都」にマッチ）、ASCII は大小区別なし
- 読みはカナ指定を推奨（例: `GHQ` → `ジーエイチキュー`）。英数字の略語や数字、ユーザー名などの読み指定に
- **CSV インポート／エクスポート**対応（1行 = `表記,読み`・UTF-8・先頭カンマ区切り／`#` 行はコメント）

### 棒読みちゃん互換プロトコル

**TCP 50001**（リトルエンディアン、1接続で複数パケット可）:

| Offset | 型 | フィールド | 値 |
|---|---|---|---|
| 0 | Int16 | コマンド | 0x0001 読み上げ / 0x0010 ポーズ / 0x0020 再開 / 0x0030 スキップ（拡張: 0x0000 停止＋クリア） |
| 2 | Int16 | 速度 | 50〜300、-1=設定値 |
| 4 | Int16 | 音程 | 50〜200、-1=設定値（**Irodori-TTS に音程制御なし→無視**） |
| 6 | Int16 | 音量 | 0〜100、-1=設定値 |
| 8 | Int16 | 声質 | 0=既定、1..N=声色プロファイルN、10001+（SAPI5相当）→既定にフォールバック |
| 10 | Byte | 文字コード | 0=UTF-8 / 1=UTF-16LE / 2=Shift-JIS |
| 11 | Int32 | 本文バイト長 | |
| 15 | Byte[] | 本文 | |

**HTTP 50080**: `GET /talk?text=...[&voice=1&speed=100&pitch=100&volume=100]`
拡張: `GET /pause` `/resume` `/skip` `/stop` `/clear` `/status`（JSON） `/exit`（アプリの完全終了。loopbackのみ）

**ウィンドウの［×］はトレイ最小化**（棒読みちゃん同仕様。アプリは稼働継続）。完全終了は
トレイアイコン右クリック→［終了］、または `http://127.0.0.1:50080/exit`。
最小化時はトレイアイコンの場所を示すバルーンヒントが表示されます。

### 品質モード

| モード | チェックポイント | 生成 | 初発話レイテンシ* | voice caption |
|---|---|---|---|---|
| 高品質 | Irodori-TTS-v5-Small | RF 40ステップ (fp32) | 約1.3秒 | ○（声デザイン対応） |
| 高速 | Irodori-TTS-v5-Small-MF | MeanFlow 4ステップ (bf16) | 約0.5秒 | **×** |
| CPU | Irodori-TTS-v5-Small-MF | MeanFlow 4ステップ (fp32・CPU実行) | 約2秒 | **×** |

\* RTX 5080、1文（数秒）の場合。長文はサーバー側の自動チャンク分割で文ごとに順次生成。

**CPUモード**: GPU/VRAM を**一切使わず**に MeanFlow を fp32 で CPU 実行します（ポート8090・他モードと排他）。
GPUを積まない環境や、配信・ゲームのために VRAM を空けたい場合に有用です。
実測（本機）では合成速度はリアルタイムの約0.4〜0.6倍（実より速い）で、コメント読み上げに実用になります。
チェックポイントは `FastCheckpoint` 設定を共有します（高品質モデルをCPUで動かすことも可能ですが大幅に遅くなります）。

**重要 — MeanFlow の制約**: 高速モード（およびCPUモード）のモデルは voice caption なしで蒸留されているため、
**キャプションによる声デザインが使えません**（サーバーが 400 で拒否）。アプリはこれらのモードでは
voice_caption を自動除外し、警告をログに出ます。

- 高速モードで**固定の声**にするには: 参照音声（30秒以上推奨、自分の声または同意済みの声のみ）を
  `server/voices/` に置き（例: `myvoice.wav`）、声色プロファイルの **Voice ID** をそのファイル名に設定。
- 参照音声なしの高速モードは無条件生成になるため、コメントごとに声質が変わる可能性があります。
- 声キャプションで声を制御したい場合は高品質モードを使ってください。

### 声色プロファイル

`settings.json` の `Voices[]`（設定ダイアログの［追加...］／［詳細編集...］からも編集可）:

```json
{ "Name": "表示名", "VoiceId": "none または参照音声名", "VoiceCaption": "話者の説明", "StyleCaption": "話し方の説明", "Seed": 12345 }
```

TCP 声質 1..N がこの順に対応します（0 は先頭＝既定）。

#### 詳細編集ダイアログ（設定 → ［詳細編集...］）

- **シード（再現性）**: 「固定シードを使う」をオンにすると `irodori.seed` として送信され、
  同じテキスト＋同じシードなら毎回同じ音が再現できます。オフのときはランダムで、
  使用されたシードは読み上げログに `seed=…` として記録されるので、
  気に入った声が聞こえたらその値をプロファイルに設定すれば再現できます。
- **サンプル音声（voice クローン）**: ［サンプル音声を選択...］で wav/flac/mp3 等
  （30秒以上推奨）を選ぶと、［OK］でサーバーの `voices/` フォルダに
  `<Voice ID>.<拡張子>` として登録されます（サーバーの再起動不要・次回合成から即反映）。
  Voice ID は英数字と `_` `-` のみ。［登録を削除］でサーバーから削除できます。
- **プレビュー**: 編集内容そのもの（未保存でも）で試聴できます。
  ※高速モード（MeanFlow）では Voice caption が無視される点に注意（参照音声とStyle captionは有効）。

## 設定（settings.json、exe と同じフォルダ）

| キー | 既定 | 説明 |
|---|---|---|
| TcpPort / HttpPort | 50001 / 50080 | 棒読みちゃん標準ポート |
| BindLoopbackOnly | true | ループバックのみリッスン（LAN 公開しない） |
| QualityServerUrl / FastServerUrl / CpuServerUrl | 127.0.0.1:8088 / :8089 / :8090 | サーバー URL |
| UseFastMode / UseCpuMode | true / false | 起動時モード（高品質・高速・CPUの3択排他） |
| ManageTtsServer | true | アプリがTTSサーバーの起動/停止を自動管理（VRAM節約の核） |
| StopServerOnExit | true | アプリ終了時に（アプリが起動した）サーバーも停止 |
| StopForeignServerOnSwitch | true | モード切替時に他モードのサーバー（外部起動含む）も停止 |
| ServerLoadTimeoutSec | 300 | サーバー読み込み待ちの上限秒数 |
| ServerDir | ""（自動検出） | Irodori-TTS-Server フォルダ |
| ServerPython | ""（自動） | server\.venv\Scripts\python.exe → 無ければ uv |
| QualityCheckpoint / FastCheckpoint | v5-Small / v5-Small-MF | モデル |
| QualityPrecision / FastPrecision | fp32 / bf16 | 計算精度（VRAMはbf16で大幅減） |
| DefaultSpeed / DefaultVolume | 100 / 100 | -1 指定時のデフォルト |
| Voices[] | 2件 | 声色プロファイル |

## トラブルシュート

- **接続拒絶／応答なし** → サーバー未起動、または読み込み中。アプリログと
  `server/server.log`・`server/server-fast.log`・`server/server-cpu.log`、ステータスバーの「読み込み中」表示を確認。
  自動管理を無効にしている場合は `start-server.bat quality|fast` を実行。
- **VRAM 占有量が想定と違う** → 正常時は1台分（高速bf16≈5GB／高品質fp32≈6.5GB）。
  アプリの強制終了などで孤児サーバーが残った場合は `stop-server.bat` で片付けてください。
  高品質側も減らしたい場合は settings.json の `QualityPrecision` を `bf16` に。
- **ポート競合** → settings.json の TcpPort/HttpPort を変更（サーバー側ポートは
  QualityServerUrl/FastServerUrl にも反映される）。
- **ログ** → `app/bin/Release/net10.0-windows/logs/app.log`、`server/server.log`、
  `server/server-fast.log`（アプリ管理起動時は毎回上書き）。
- **初回合成が遅い** → モデルDL+ロード込み。2回目以降は高品質≈1.3秒／高速≈0.4秒（RTX 5080実測）。
  モード切替直後の1件目はCUDAウォームアップで一時的に遅い。

## 既知の制限 / 未実装

- 音程（ピッチ）制御: Irodori-TTS にパラメータなし→無視。
- 棒読みちゃんのコメント内タグ機能（`y)` などのコマンド）: 未実装（将来作業）。
- 辞書機能（読み方登録）: 未実装。Irodori-TTS はモデル自体が文脈で読みを解決する（正答率95%）ため影響小。
- 声のクローン利用はモデルの倫理制限に従うこと（本人同意のない声の複製・なりすまし禁止）。

## ビルド

```powershell
cd app
dotnet build -c Release   # → app\bin\Release\net10.0-windows\IrodoriReader.exe
```

## ライセンス

- アプリコード: 個人利用・改変自由（別途指定なし。公開時は GPL 等を選ぶこと）
- Irodori-TTS-Server: MIT
- Irodori-TTS-v5-Small / -MF: MIT ＋ 倫理制限（モデルカード参照）