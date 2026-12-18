# C# 実装の構成メモ

Rust 版 `tracker-hub` の構成と、C# 版での対応をまとめます。プロトコルと較正の仕様は
[`protocol.md`](protocol.md)、[`calibration.md`](calibration.md) を参照してください。

## プロジェクトの対応

| Rust | C# | 内容 |
| --- | --- | --- |
| `tracker-hub-protocol` | `src/TrackerHub.Protocol` | フレーム、Pose バイナリ、CBOR コーデック |
| （planned `tracker-hub-client`） | `src/TrackerHub.Client` | コンシューマ/バックエンド接続、自動再接続クライアント、パス解決、samples 設定 |
| `tracker-hub-core` | `src/TrackerHub.Core` + `src/TrackerHub.Daemon` | デーモン本体と実行ファイル `tracker-hub` |
| `tracker-hubctl` | `src/TrackerHub.Cli` | CLI サブコマンド（TUI は無し） |
| `tracker-hub-gui` | `src/TrackerHub.Gui` | Avalonia MVVM ダッシュボード |
| `tools/fake-backend` | `tools/TrackerHub.FakeBackend` | 合成バックエンド |
| `tracker-hub-vut` (C++) | `tools/TrackerHub.Vut` + `native/vut_shim.cpp` | C# 実装 + C ABI シム |

## スレッドモデル

- **Hub**: `RunUntilAsync` がコンシューマ/バックエンドの `Socket` をバインドし、接続ごとにタスクを起動します。
  状態（レジストリ、状態ストア、較正マネージャ）はロックで保護し、非同期 re-entrancy による状態の食い違いを避けています。
- **接続ごとの構成**: 読み取りループ、イベント配信ループ（コンシューマ）、制御書き込みループ（バックエンド）、
  および単一の書き込みループ。書き込みを 1 本に集約してフレームの順序とシーケンス番号を保証します。
- **イベント配信**: `EventBus` が購読者ごとに容量 2048 の bounded channel を持ちます。あふれた購読者は
  `lagged` フラグが立ち、次のループで最新の `TRACKER_LIST` を再送します（tokio broadcast と同等）。
- **較正**: ソルバは `Task.Run` 上で実行します。1500 サンプルの全ペア差分（約 112 万組）の計算を
  接続の読み取りループから切り離すためです。
- **GUI**: `HubClient` がバックグラウンドで自動再接続し、`HubSnapshot` をロック内でコピーして公開します。
  `Services/HubConnectionService` が 50 ms の `DispatcherTimer` でスナップショットを取り込み、`Subject<HubSnapshot>` で
  ViewModel 群に配信します。ViewModel は ReactiveUI（`ReactiveObject` + `[Reactive]` + `IReactiveCommand`、
  AvatarExplorer.UI と同じ構成）で、パネルごとに `ViewModels/Panels/*` と `Views/Panels/*` が 1 対 1 に対応します。
  項目 VM は in-place 更新し、`SelectedTracker` の変更を `WhenAnyValue` / `CombineLatest` で各パネルへ伝播します。

## プロトコル実装の要点

- フレーム: 20 バイトヘッダ（`THUB`、1.0、type u16、length u32、sequence u64、すべてリトルエンディアン）
- Pose バイナリ: 仕様のオフセットを `BinaryPrimitives` で明示的に読み書き（構造体パディングに依存しない）
- CBOR: `System.Formats.Cbor` の低レベル API でメッセージごとにエンコード/デコード。
  - フィールド順は Rust 構造体の定義順に一致（Rust 版とバイト単位で一致することをゴールデンテストで確認）
  - デコードはキー順不同、未知キーは `SkipValue`、欠損キーは serde 既定値
    （`role="none"`、`reference_space="hmd_origin"`、`clock="monotonic"`、`poses=true`、`features=[]` など）
  - `Option<T>` は CBOR `null` として扱い、`BackendControl` は `None` のフィールドを出力しない
  - float は 32/64 ビットどちらでも読み取れる
- バージョン検査、`SO_PEERCRED` による同一 UID 検査、ソケットのパーミッション（ディレクトリ 0700 / ソケット 0600）は Rust 版と同じ

## 較正ソルバ

Rust 版（nalgebra）の計算手順を double 精度でそのまま移植しています。

- 回転: ペア間の差分回転軸から共分散行列を作り、3×3 SVD で Kabsch 解（反射補正付き）
- 並進: 回転を適用したサンプルから最小二乗の係数行列を組み立てる。Rust 版は薄い SVD で解くが、
  MathNet の SVD は m×m の U を確保するため約 6 万行の行列には使えない。
  正規方程式（3×3）の SVD 擬似逆行列で解き、特異なら `Degenerate` とする
- マウント回転の推定、連続補正（`ContinuousUpdate`）、偏差計算は `Solver.cs` を参照

## 永続化

- `state.json`: `{ "trackers": { "<id>": { "enabled": bool, "role": "..." } } }`
- `calibrations.json`: `{ "version": 1, "groups": { "<group>": { "mode", "state", "reference",
  "calibration_tracker", "space_fingerprint", "transform": { "position": [3], "orientation": [4] },
  "deviation_m", "deviation_deg" } } }`
- `samples`: 1 行の整数（50〜5000、既定 1500）。CLI と GUI で共有
- いずれも一時ファイルに書いてから rename します

## VUT シム

`tools/TrackerHub.Vut/native/vut_shim.cpp` は `vive::ITrackerSubscriber` を実装し、コールバックを
C の関数ポインタ（`th_callbacks`）に変換します。`th_tracker_data` は C# 側の明示レイアウト構造体と
同じ 80 バイト配置で、`static_assert` でオフセットを固定しています。`libvutshim.so` は
`-Wl,-rpath,'$ORIGIN'` でリンクされ、同じディレクトリの `libultimate-tracker.so` を読み込みます。
