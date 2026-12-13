# Tracker Hub 全体像

> これは日本語の学習用ガイドです。正式な設計資料は英語の
> [`architecture.md`](docs/architecture.md)、[`protocol.md`](docs/protocol.md)、
> [`calibration.md`](docs/calibration.md) を参照してください。

## 目次

- [0. 10行でいうと](#0-10行でいうと)
- [1. リポジトリとプロセス](#1-リポジトリとプロセス)
- [2. データモデル](#2-データモデル)
- [3. 通信プロトコル](#3-通信プロトコル)
- [4. データフロー](#4-データフロー)
- [5. キャリブレーション](#5-キャリブレーション)
- [6. ライフサイクル](#6-ライフサイクル)
- [7. WiVRn / xrizer / VUT](#7-wivrn--xrizer--vut)
- [8. フロントエンドとインストール](#8-フロントエンドとインストール)
- [9. 設計上の重要な判断](#9-設計上の重要な判断)
- [10. コードを読む順番](#10-コードを読む順番)
- [11. 現状の制約と今後](#11-現状の制約と今後)

---

## 0. 10行でいうと

Tracker Hub は、**「トラッカーを取得する部分」と「WiVRn に渡す部分」を分離するデーモン**です。

```text
VUT / Lighthouse / SlimeVR ...   ← バックエンド（別プロセス）
        │  native pose
        ▼
   tracker-hub core              ← 状態・較正・永続化の唯一の管理者
        │  calibrated pose
        ▼
      WiVRn                      ← generic tracker として公開
        │
        ▼
      xrizer → SteamVR / VRChat
```

- バックエンドは**自分の空間の姿勢**だけを返す
- Hub が**空間ごとの剛体変換**を決めて HMD origin に落とす
- WiVRn は「VUT とは何か」を知らない
- 較正・ロール・ON/OFF・電源・ホットプラグは Hub が持つ
- コアは Rust、VUT バックエンドは C++、WiVRn 側は薄い C++ アダプタ

---

## 1. リポジトリとプロセス

| リポジトリ / プロセス | 役割 |
| --- | --- |
| `tracker-hub` | Rust コア、プロトコル、CLI、TUI、GUI、テスト |
| `tracker-hub-vut` | C++ の VUT バックエンド。HTC SDK をリンク |
| `WiVRn` ローカルフォーク | `tracker_hub_client` / `tracker_hub_source` / `wivrn_external_tracker` |
| `xrizer` ローカルフォーク | generic tracker を SteamVR に正しく見せるパッチ |
| `vive-ultimate-tracker-sdk` | HTC の SDK。VUT バックエンドだけが触る |

実行時:

```text
systemd --user
├── tracker-hub.service
│   ├── tracker-hub-vut        ← core が spawn / supervise
│   └── future backends
├── wivrn-server
└── xrizer                     ← ゲーム / SteamVR がロード
```

Hub は**ユーザーデーモン**で、root も OpenXR も Monado も不要です。

---

## 2. データモデル

### Source（空間）

バックエンドが宣言する「ネイティブ空間」の単位です。

- 例: `vut:default`
- 1つのバックエンドが複数の source を持ってもよい
- 同じ source のトラッカーは**同じ座標系**を共有する
- 較正グループは **source 単位**

### Tracker

Hub が割り当てる安定 ID と index を持ちます。

- `id`: `source/serial` 形式（例: `vut:default/FA5BH3B00189`）
- `index`: WiVRn の固定スロットに対応する番号
- `role`: `left_foot` など（SteamVR 側の割り当ては手動）
- `enabled`, `connected`, `battery`, `source`, `group`

### Calibration group

source ごとの**剛体変換**です。

```text
T_group = (R, t)
play_pose = T_group * native_pose
```

- 回転 + 並進のみ（スケールなし）
- グループ内の全トラッカーに同じ変換を適用
- VUT を較正しても Lighthouse の変換には影響しない

### 状態の保存先

| 内容 | 場所 |
| --- | --- |
| 設定 | `~/.config/tracker-hub/config.toml` |
| 較正 | `~/.config/tracker-hub/calibrations.json` |
| サンプル数 | `~/.config/tracker-hub/samples` |
| ロール / ON/OFF | `~/.local/state/tracker-hub/state.json` |
| ソケット | `$XDG_RUNTIME_DIR/tracker-hub/{consumer,backend}.sock` |

---

## 3. 通信プロトコル

2種類の UNIX ソケットがあります。

```text
consumer.sock  ← WiVRn, tracker-hubctl, GUI
backend.sock   ← tracker-hub-vut, future backends
```

### フレーミング

- 20 バイトのヘッダー
- マジック `THUB`（`0x4255_4854`）
- プロトコルバージョン 1
- メッセージタイプ + シーケンス + ペイロード長
- 最大ペイロード 64 KiB
- 制御メッセージは **CBOR**
- 姿勢は**固定バイナリ**（毎フレームの CBOR を避ける）
- 時刻は `CLOCK_MONOTONIC` ナノ秒
- 座標系は OpenXR（右手系、+X right、+Y up、−Z forward、メートル）

### Consumer 側の主なメッセージ

- `HELLO` / `WELCOME`
- `TRACKER_LIST` / `TRACKER_STATE` / `TRACKER_POSE` / `TRACKER_REMOVED`
- `REFERENCE_FRAME`（WiVRn → Hub の HMD / 左右コン姿勢）
- `SET_ENABLED` / `SET_POWER` / `SET_ROLE`
- `CALIBRATE` / `CANCEL_CALIBRATION` / `CALIBRATION_STATUS`
- `PING` / `PONG`

### Backend 側の主なメッセージ

- `BACKEND_HELLO` / `BACKEND_WELCOME`
- `SOURCE_INFO`
- `TRACKER_ADDED` / `BACKEND_TRACKER_POSE` / `BACKEND_TRACKER_STATE` / `BACKEND_TRACKER_REMOVED`
- `BACKEND_CONTROL`（enable / power / pair / identify）
- `BACKEND_SHUTDOWN`

---

## 4. データフロー

### 姿勢の流れ

```text
VUT SDK
  → tracker-hub-vut
  → backend.sock (native pose)
  → core: registry + calibration
  → consumer.sock (calibrated pose)
  → WiVRn: wivrn_external_tracker
  → xrizer: generic tracker
  → SteamVR / VRChat
```

Hub はバックエンドから来た**生の姿勢**を較正し、consumer にだけ渡します。バックエンドは較正を知りません。

### 参照姿勢の流れ

```text
WiVRn HMD / 左右コン
  → REFERENCE_FRAME (HMD origin, CLOCK_MONOTONIC)
  → core: CalibrationManager
  → サンプルとペアリング
  → グループ変換の推定
```

参照フレームは常に **HMD origin** です。VUT の世界座標とは別物なので、グループ変換で橋渡しします。

### 制御の流れ

```text
tracker-hubctl / GUI / WiVRn dashboard
  → SET_ENABLED / SET_ROLE / SET_POWER / CALIBRATE
  → core
  → registry / calibration / backend control
  → TRACKER_STATE / CALIBRATION_STATUS
```

---

## 5. キャリブレーション

### 5.1 グループ単位

```text
VUT world ─── T_vut ───┐
Lighthouse ── T_lh ────┼──▶ HMD origin ──▶ WiVRn
SlimeVR ───── T_slime ─┘
```

- 各 source が自分の `T_group` を持つ
- 空間が違うのは前提
- すでにプレイ空間なら `identity`
- 重力は合っているが yaw / 原点が違うなら yaw + translation
- 未知の SLAM world ならフル rigid

### 5.2 one-shot

1. トラッカー姿勢と参照姿勢を **50 ms 以内**でペアリング
2. N サンプル集める（デフォルト 1500）
3. 回転を「回転差分の軸」から Kabsch / SVD で推定
4. 並進を最小二乗で推定
5. **マウント回転**を推定
6. 位置誤差と「マウント回転を除いた向きの残差」で合格判定

マウント回転は、較正用トラッカーを参照デバイスに**どう固定したか**という物理的な回転です。グループ変換には焼き込まず、メッセージに `mount offset 126 deg ignored` のように表示します。

### 5.3 translation-only

コントローラーを参照にすると、位置は正確でも向きが不安定なことがあります。その場合:

- 既存の回転を維持
- 位置サンプルから並進だけ更新
- one-shot が「位置は小さいが向きの残差が大きい」場合、自動フォールバック
- 明示的には `--mode translation_only`

### 5.4 continuous

HMD に固定したトラッカー向けです。

- 毎姿勢で小さく補正（alpha 0.02）
- 2 m / 90° を超える補正が 5 秒続くと `degraded`
- 5 秒ごとに保存
- `cancel` で停止し、`mode=none` を永続化

### 5.5 HMD origin の変化

HMD が大きく跳んだ場合（5 m / 120° 超）は、全グループを `degraded` にします。プレイ空間の再センタリングで全変換が古くなるためです。将来は `space_fingerprint` と共通差分で救う設計余地があります。

---

## 6. ライフサイクル

### 起動

```text
systemd
  → tracker-hub
  → config.toml 読み込み
  → consumer.sock / backend.sock 作成
  → 設定された backend を spawn
  → backend が BACKEND_HELLO
  → SOURCE_INFO / TRACKER_ADDED
  → registry に登録
```

### WiVRn セッション開始

```text
wivrn-server
  → tracker_hub_client が consumer.sock に接続
  → HELLO（slots=8, poses=true）
  → TRACKER_LIST 受信
  → 固定スロットにマッピング
  → 参照姿勢を 100 Hz で送信
  → 較正済み姿勢を受信
```

### ホットプラグ

```text
トラッカー電源 OFF
  → backend が TRACKER_REMOVED / STATE
  → Hub が connected=false
  → WiVRn / xrizer に伝播

電源 ON
  → TRACKER_ADDED
  → 同じ ID / index に復帰
```

### バックエンド監視

- 起動失敗・終了時に指数バックオフ（1s → 30s）
- 停止時は SIGTERM → 5 秒 → SIGKILL
- Hub 終了時にバックエンドも停止

---

## 7. WiVRn / xrizer / VUT

### WiVRn 側

- **上流 WiVRn に VUT 処理はない**
- ローカルフォークに汎用アダプタだけを追加
- `tracker-slots` の固定プールを `static_xdevs` に登録
- 固定なのは Monado のデバイス列挙がセッション中に変わらないため
- Hub の index をスロットに対応付け
- 参照姿勢は HMD / 左右コンの grip pose
- ダッシュボードの `Trackers` に Hub の状態をマージ

### xrizer 側

- generic tracker の metadata を更新
- 姿勢の到着状況から connected を判定
- model / tracking system / manufacturer 名を設定
- ロールを名前に含める
- SteamVR の body role 割り当ては**手動**

### VUT バックエンド

- HTC SDK をリンクする独立 C++ プロセス
- SDK の Isaac Sim 座標（X forward, Y left, Z up）を OpenXR に変換
- SDK タイムスタンプを `CLOCK_MONOTONIC` に変換
- serial / battery / state / power off / pair / identify
- VIVE Hub とは排他
- source は `vut:default`

---

## 8. フロントエンドとインストール

### `tracker-hubctl`

- `status` / `list` / `poses`
- `dashboard`（TUI）
- `calibrate` / `cancel`
- `set-enabled` / `set-role` / `set-power`
- `poses` は較正済み位置を表示し、トラッカーの識別に使える

TUI の主なキー:

| キー | 動作 |
| --- | --- |
| `j` / `k` | 選択 |
| `h` / `l` / `r` | HMD / 左コン / 右コンで one-shot |
| `C` | continuous モードの on/off |
| `t` | translation-only |
| `+` / `-` | サンプル数 |
| `e` | enable/disable |
| `c` | キャンセル |
| `q` | 終了 |

### GUI

- `tracker-hub-gui`（eframe/egui）
- 同じ操作をマウスで実行
- 選択中トラッカーの姿勢、HMD / 左右コンの参照位置、マウント回転、較正進捗を表示
- Continuous チェックボックス
- Samples 欄（デフォルト 1500）

### サンプル数

- GUI / TUI / CLI で共有
- 保存先: `~/.config/tracker-hub/samples`
- デフォルト: **1500**
- CLI の `--samples` を明示すると、その値も保存される

### インストール

```sh
./install.sh
```

- `~/.local/bin` に `tracker-hub` / `tracker-hubctl` / `tracker-hub-gui`
- `tracker-hub.service`（systemd user unit）
- デスクトップエントリ
- 設定ファイル（既存があれば保持）

アンインストール:

```sh
./uninstall.sh
./uninstall.sh --purge   # 設定・較正・状態も削除
```

---

## 9. 設計上の重要な判断

| 判断 | 理由 |
| --- | --- |
| デーモン + 薄いクライアント | クラッシュ分離、独立ライフタイム、言語分離 |
| バックエンドは別プロセス | HTC SDK のライセンス・排他・クラッシュを隔離 |
| 較正はグループ単位 | 同じ source のトラッカーは同じ世界座標を共有する |
| WiVRn は VUT を知らない | 上流を汚さず、Lighthouse / SlimeVR を足せる |
| 固定スロット | Monado の `static_xdevs` が固定 |
| マウント回転をグループに入れない | 較正用トラッカーの物理的な持ち方であり、全トラッカーに適用すると誤る |
| translation-only | コントローラー参照の向きが不安定なときの実用的な逃げ道 |
| 1 クロック・1 座標系 | バックエンドの端で OpenXR / メートル / monotonic に変換 |

---

## 10. コードを読む順番

1. **設計**
   - `docs/architecture.md`
   - `docs/protocol.md`
   - `docs/calibration.md`

2. **プロトコル**
   - `crates/tracker-hub-protocol/src/framing.rs`
   - `messages.rs`
   - `pose.rs`

3. **コアの実行ループ**
   - `crates/tracker-hub-core/src/hub.rs`
     - consumer 接続
     - backend 接続
     - イベント配信
     - 姿勢の較正適用

4. **状態管理**
   - `registry.rs`（ID / index / role / enabled）
   - `state.rs`（永続化）
   - `supervisor.rs`（バックエンド起動・再起動）
   - `config.rs`

5. **較正**
   - `calibration/mod.rs`（サンプル収集・モード・状態）
   - `calibration/solver.rs`（回転・並進・マウント回転）
   - `calibration/transform.rs`（合成・逆・偏差）

6. **テスト**
   - `tests/e2e.rs`
   - `tests/calibration_e2e.rs`

7. **バックエンド**
   - `tracker-hub-vut/src/backend_client.cpp`
   - `vut_source.cpp`（座標・時刻・状態変換）

8. **WiVRn アダプタ**
   - `server/driver/tracker_hub_client.cpp`
   - `tracker_hub_source.cpp`
   - `wivrn_external_tracker.cpp`
   - `wivrn_session.cpp`

9. **xrizer**
   - `src/input/devices.rs`
   - `src/input.rs`

---

## 11. 現状の制約と今後

- 実装済み: VUT、one-shot、continuous、translation-only、ホットプラグ、GUI/TUI、systemd、xrizer
- 未実装: Lighthouse / SlimeVR バックエンド
- SteamVR のロール割り当ては手動
- 空きスロットは disconnected として見える
- HMD 再センタリング時は全グループ再較正（将来は共通差分で救う）
- 同じ空間を共有する複数 source は、将来的に `space` ID で同じグループにまとめる
- VIVE Hub と VUT バックエンドは同時に使えない

---

## 参考

- [`architecture.md`](docs/architecture.md)
- [`protocol.md`](docs/protocol.md)
- [`calibration.md`](docs/calibration.md)
- [`wivrn-integration.md`](docs/wivrn-integration.md)
- [`vut-backend.md`](docs/vut-backend.md)
- [`xrizer-integration.md`](docs/xrizer-integration.md)
- [`hardware-validation.md`](docs/hardware-validation.md)
