# Tracker Hub (C# edition)

WiVRn 向けのトラッカー集約・較正デーモン **Tracker Hub** の C# / .NET 10 実装です。
Rust 版 [`tracker-hub`](../tracker-hub) の 4 クレート（protocol / core / tracker-hubctl / tracker-hub-gui）を移植し、
VUT バックエンドも C# で書き直しています。

- **プロトコル 1.0 完全互換**: Rust 版コア、Rust/C++ 版 `tracker-hub-vut`、WiVRn アダプタとそのまま混在できます
- **Avalonia 12 のデスクトップ UI**: シンプルな 1 ウィンドウ構成。較正・ロール変更・有効/無効・電源オフを GUI から操作
- **VUT バックエンド同梱**: HTC SDK は C++ なので、薄い C ABI シム（`libvutshim.so`）経由で呼び出します
- **Linux 専用**: Unix ドメインソケット、`SO_PEERCRED` による UID 検査、SIGTERM、systemd user unit を使用します

> TUI ダッシュボード（`tracker-hubctl dashboard`）は移植していません。
> CLI サブコマンドと Avalonia GUI を用意しています。

## プロジェクト構成

```text
tracker-hub-csharp/
├── TrackerHub.slnx
├── install.sh                       # ビルド・~/.local への導入・systemd/desktop 登録
├── config.example.toml
├── src/
│   ├── TrackerHub.Protocol/         # THUB フレーム、CBOR メッセージ、固定長バイナリ Pose
│   ├── TrackerHub.Client/           # 再接続付きコンシューマクライアント、ソケットパス解決、samples 設定
│   ├── TrackerHub.Core/             # Hub、レジストリ、永続化、較正、バックエンド監督、設定
│   ├── TrackerHub.Daemon/           # 実行ファイル tracker-hub（Core を起動するだけ）
│   ├── TrackerHub.Cli/              # 実行ファイル tracker-hubctl
│   └── TrackerHub.Gui/              # 実行ファイル tracker-hub-gui（Avalonia + ReactiveUI の MVVM）
├── tools/
│   ├── TrackerHub.FakeBackend/      # 実行ファイル fake-backend（合成トラッカー）
│   └── TrackerHub.Vut/              # 実行ファイル tracker-hub-vut + native/vut_shim.cpp
├── tests/
│   ├── TrackerHub.Protocol.Tests/   # フレーム・Pose・CBOR の単体テスト
│   ├── TrackerHub.Core.Tests/       # 変換・ソルバ・較正マネージャ・レジストリ・Hub の e2e
│   ├── TrackerHub.Interop.Tests/    # Rust 版から採取したゴールデンフレームとの一致テスト
│   └── TrackerHub.Gui.Tests/        # Avalonia ヘッドレスでの GUI 統合テスト
├── docs/
│   ├── protocol.md                  # プロトコル 1.0 仕様（Rust 版から継承）
│   ├── calibration.md               # 較正の仕様と数学（Rust 版から継承）
│   └── architecture.md              # C# 実装の構成メモ
└── COPYING                          # GPL-3.0-or-later
```

実行ファイル名は Rust 版と同じ（`tracker-hub` / `tracker-hubctl` / `tracker-hub-gui` / `fake-backend`）なので、
既存の systemd unit・スクリプト・WiVRn 側の設定をそのまま使えます。

## 必要なもの

- .NET 10 SDK（ビルド時。実行も framework-dependent なら .NET 10 ランタイム）
- Linux（x64 または arm64）
- GUI は X11 または Wayland（Avalonia 12.2.2）
- VUT バックエンドを使う場合のみ: VIVE Ultimate Tracker SDK（`vive-ultimate-tracker-sdk/`）と VUT ドングル

主要な NuGet パッケージ: `System.Formats.Cbor`、`Tomlyn`、`MathNet.Numerics`、`Avalonia` 12.2.2、
`ReactiveUI.Avalonia` 12.1.9、`ReactiveUI.SourceGenerators` 7.2.0、`System.Reactive` 7.0.0、`xunit`
（GUI テストのみ `xunit.v3` + `Avalonia.Headless.XUnit`）。
バージョンは `Directory.Packages.props` で一元管理しています。

## ビルドとテスト

```sh
dotnet build TrackerHub.slnx -c Release
dotnet test TrackerHub.slnx
```

## 動かしてみる（開発時）

デーモン・バックエンド・CLI はすべてソケットの場所を引数で指定できます。

```sh
# ターミナル 1: デーモン
dotnet run --project src/TrackerHub.Daemon -- --runtime-dir /tmp/tracker-hub --log-level debug

# ターミナル 2: 合成バックエンド（3 台のダミートラッカー）
dotnet run --project tools/TrackerHub.FakeBackend -- --runtime-dir /tmp/tracker-hub --trackers 3

# ターミナル 3: 操作
dotnet run --project src/TrackerHub.Cli -- --runtime-dir /tmp/tracker-hub list
dotnet run --project src/TrackerHub.Cli -- --runtime-dir /tmp/tracker-hub poses --seconds 3
dotnet run --project src/TrackerHub.Cli -- --runtime-dir /tmp/tracker-hub set-role fake:default/FAKE000 left_foot
dotnet run --project src/TrackerHub.Cli -- --runtime-dir /tmp/tracker-hub set-enabled fake:default/FAKE000 false
dotnet run --project src/TrackerHub.Cli -- --runtime-dir /tmp/tracker-hub set-power fake:default/FAKE000 off
dotnet run --project src/TrackerHub.Cli -- --runtime-dir /tmp/tracker-hub status

# GUI
dotnet run --project src/TrackerHub.Gui -- --runtime-dir /tmp/tracker-hub
```

デーモンとバックエンドのログは標準エラー出力に出ます。

### CLI サブコマンド

```text
tracker-hubctl [--socket PATH] [--runtime-dir DIR] <COMMAND>

  status                         サーバー概要・トラッカー一覧・較正状態
  list                           トラッカー一覧
  set-enabled <ID> <true|false>  有効/無効の切り替え
  set-role <ID> <ROLE>           ロール設定
  set-power <ID> <POWER>         電源コマンド（例: off）
  poses [--seconds N] [--interval-ms MS]   較正済み Pose の表示（既定 5 秒 / 1000 ms）
  calibrate <GROUP> <TRACKER> [--reference hmd|left_controller|right_controller]
            [--mode one_shot|continuous|translation_only] [--samples N]
  cancel <GROUP>                 較正のキャンセル
```

`samples` を省略した `calibrate` は `$XDG_CONFIG_HOME/tracker-hub/samples`（既定 1500、50〜5000）を使います。

### GUI

- **左ペイン**: トラッカー一覧（index / 短縮 ID / バッテリー / 接続 / ON-OFF）と選択、較正ボタン
  （HMD / Left / Right / Refine offset / Cancel）、サンプル数、Continuous チェック
- **右ペイン**: 選択トラッカーの詳細、Role の即時変更 ComboBox、Enable/Disable・Power off ボタン
  （Power off は `power` 対応バックエンドのみ）、ライブ Pose（位置・クォータニオン・受信からの経過時間・有効フラグ）、
  リファレンス（HMD / 左右コントローラ位置と選択トラッカーとの距離・角度）、較正グループごとの
  進捗バー・状態・偏差・メッセージ
- **フッター**: 操作ステータスと Hub からのメッセージ
- **ショートカット**: `h`/`l`/`r` 較正、`t` オフセットのみ再調整、`e` 有効/無効、`c` キャンセル、
  `C`（Shift+C）Continuous 切替、`j`/`k` 選択移動、`+`/`-` サンプル数、`q` 終了
- 接続が切れた場合は 1 秒ごとに自動再接続します（切断中の操作は破棄）

#### MVVM 構成（AvatarExplorer.UI と同じ ReactiveUI パターン）

`AvatarExplorer.UI` と同じパッケージ（`ReactiveUI.Avalonia` + `ReactiveUI.SourceGenerators` + `System.Reactive`）と
書き方で統一しています。`Program.cs` で `.UseReactiveUI(...)` と `.RegisterReactiveUIViewsFromEntryAssembly()` を設定します。

```text
src/TrackerHub.Gui/
├── Services/HubConnectionService.cs    # HubClient を所有し、50 ms ごとのスナップショットを IObservable で配信
├── ViewModels/
│   ├── ViewModelBase.cs                # ReactiveObject（全 ViewModel の基底）
│   ├── MainWindowViewModel.cs          # ヘッダー/フッター、子 VM の所有、キーショートカット
│   ├── Component/
│   │   ├── TrackerItemViewModel.cs     # 一覧の 1 行＋詳細表示のデータ
│   │   └── CalibrationItemViewModel.cs # 較正グループ 1 件
│   └── Panels/
│       ├── TrackerListViewModel.cs
│       ├── CalibrationControlViewModel.cs   # Samples / Continuous / 較正コマンド
│       ├── TrackerDetailViewModel.cs        # Role 変更・Enable/Disable・Power off
│       ├── PoseViewModel.cs
│       ├── ReferenceViewModel.cs
│       └── CalibrationGroupsViewModel.cs
└── Views/
    ├── MainWindow.axaml(.cs)           # レイアウトと KeyDown の中継のみ
    └── Panels/                         # パネルごとの UserControl（x:DataType は対応する VM）
```

- プロパティは `[Reactive] public partial ... { get; set; }`、派生表示は `this.WhenAnyValue(...).Subscribe(...)` で
  `RaisePropertyChanged`（AvatarExplorer の `BoothFilesViewModel` などと同じ形）
- 操作は `public IReactiveCommand ... { get; }` に `ReactiveCommand.Create(..., canExecute)` で定義し、
  View のボタンは `Command="{Binding ...}"` で束縛（有効/無効も自動）
- 各パネル VM は `HubConnectionService.Snapshots` を購読して自分の状態だけを更新し、
  `CompositeDisposable` で購読を破棄します。`SelectedTracker` の変更は `WhenAnyValue` で各 VM に伝播します
- 共通の見た目は `App.axaml` の `Application.Resources`（色は `DynamicResource`）とクラス Style に集約し、
  各パネルは `Classes="card"` などを付けるだけです

## インストール

```sh
./install.sh
```

既定では Release で publish し、次の場所に配置します。

- `~/.local/lib/tracker-hub/<component>/` … 本体（daemon / cli / gui / fake-backend / vut）
- `~/.local/bin/{tracker-hub,tracker-hubctl,tracker-hub-gui,fake-backend[,tracker-hub-vut]}` … 起動用ラッパー
- `~/.config/systemd/user/tracker-hub.service` … ユーザーサービス（有効化・起動まで行う）
- `~/.local/share/applications/tracker-hub-gui.desktop` … デスクトップエントリ
- `~/.config/tracker-hub/config.toml` … 無ければ作成（VUT を同梱した場合は `[backends.vut]` 有効で作成）

オプション:

- `--no-build` … 既存の `artifacts/publish` を使う
- `--no-service` … サービスを有効化・起動しない
- `--self-contained` … .NET ランタイム同梱で publish する
- `--prefix DIR` … インストール先ルートを変更（既定 `$HOME/.local`）
- 環境変数 `TRACKER_HUB_VUT_BACKEND=/path/to/tracker-hub-vut` … 新規 config に書き込む VUT バックエンドのパス

> Rust 版の `tracker-hub.service` が起動中の場合は、`install.sh` がユニットを差し替えて再起動します。
> 同じソケットを取り合うので、どちらか一方だけを起動してください。

アンインストール:

```sh
./uninstall.sh           # 設定・較正・保存状態は残す
./uninstall.sh --purge   # 設定・較正・保存状態・ランタイムディレクトリも削除
./uninstall.sh --prefix DIR
```

`uninstall.sh` はサービスを停止・無効化し、systemd unit、デスクトップエントリ、`~/.local/bin` のラッパー、
`~/.local/lib/tracker-hub` を削除します。`--purge` を付けた場合のみ `~/.config/tracker-hub` と
`~/.local/state/tracker-hub`（およびランタイムディレクトリ）も削除します。

## 設定

`config.example.toml` を参照してください。読み込み規則は Rust 版と同じです。

- 設定ファイル: `--config` で指定、無指定なら `$XDG_CONFIG_HOME/tracker-hub/config.toml`（存在する場合のみ）
- 優先順位: コマンドライン > 環境変数（`TRACKER_HUB_RUNTIME_DIR` / `TRACKER_HUB_LOG`）> 設定ファイル > 既定値
- ソケット: 既定 `$XDG_RUNTIME_DIR/tracker-hub/{consumer,backend}.sock`（`XDG_RUNTIME_DIR` が無ければ `/tmp/tracker-hub-<uid>/`）
- 状態: `$XDG_STATE_HOME/tracker-hub/state.json`（無ければ `~/.local/state/...`）
- 較正: `$XDG_CONFIG_HOME/tracker-hub/calibrations.json`（無ければ `~/.config/...`）
- `[backends.<name>]`: `enabled`、`exec`、`args`、`restart`。`exec` に `/` を含み相対パスなら設定ファイルからの相対。
  コアが起動・監視し、`TRACKER_HUB_BACKEND_SOCKET` / `TRACKER_HUB_BACKEND_NAME` を渡します。
  異常終了時は 1 秒から 30 秒までの指数バックオフで再起動し、停止時は SIGTERM → 5 秒待って SIGKILL です。

`state.json`・`calibrations.json`・`samples` は Rust 版と相互に読み書きできる形式です。

## プロトコル互換性

- フレーム（20 バイトヘッダ）、CBOR 制御メッセージ（フィールド名・既定値・未知フィールド無視・
  `BackendControl` の未指定フィールド省略）、固定長バイナリ（Pose 36 / TrackerPose 76 /
  BackendTrackerPose 80 / ReferenceFrame 124 バイト）を Rust 版と一致させています
- `tests/TrackerHub.Interop.Tests/golden/` に Rust 版デーモンが実際に送出したフレームと
  `state.json` / `calibrations.json` を保存し、C# のデコード結果と再エンコードしたバイト列の一致をテストしています
- `tests/interop-rust.sh` を使うと、手元の Rust 版バイナリと C# 版を実際にソケット越しに繋いで相互接続を確認できます

```sh
tests/interop-rust.sh                 # 既定: ../tracker-hub の target/release を使用
tests/interop-rust.sh /path/to/tracker-hub
```

## 較正

詳細は [`docs/calibration.md`](docs/calibration.md) を参照してください。実装は Rust 版の移植です。

- モード: `one_shot`（サンプル収集 → 回転・並進・マウント回転を推定）、`continuous`（付けたまま補正をブレンド）、
  `translation_only`（既存の回転を保ってオフセットのみ更新）
- リファレンス: `hmd`、`left_controller`/`left`、`right_controller`/`right`
- リファレンスの姿勢が不安定で回転推定が失敗した場合、位置の偏差が小さければ前回の回転を残してオフセットのみ更新するフォールバックあり
- 参照フレームの大きな不連続を検出すると、較正済みグループを `degraded` にします
- ソルバは MathNet.Numerics の 3×3 SVD（回転は Kabsch 法、並進は正規方程式の擬似逆行列）を使用

## VUT バックエンド（C#）

`tools/TrackerHub.Vut` が `tracker-hub-vut` を C# で実装しています。HTC SDK は C++ の仮想インターフェース
（`vive::ITrackerSubscriber`）を公開しているため、`native/vut_shim.cpp` に薄い C ABI シムを置き、
C# から P/Invoke で呼び出します。シムはポリシーを持たず、コールバックを転送するだけです。

```sh
# SDK を指定してシムと SDK ライブラリを native/prebuilt/linux-<arch>/ にビルド
tools/TrackerHub.Vut/native/build.sh                      # 既定: ../../../../vive-ultimate-tracker-sdk
tools/TrackerHub.Vut/native/build.sh /path/to/sdk

# 単体実行
dotnet run --project tools/TrackerHub.Vut -- --hub-socket /run/user/1000/tracker-hub/backend.sock
```

- 座標変換: SDK の Isaac Sim 軸（+X 前 / +Y 左 / +Z 上）→ OpenXR（+X 右 / +Y 上 / −Z 前）、
  基底クォータニオンは `(-0.5, 0.5, 0.5, 0.5)`
- 状態: `Syncing` / `BuildMap` / `Ready` を接続中として扱い、`Ready` 以外や `TrackerFlag_RotationOnly` のときは向きのみ有効
- 制御: `power=off` → `PowerOff <id>`、`pair` → `Pairing <id>`、`identify` → `Echo <id>`（電源 ON は SDK 非対応）
- タイムスタンプ: SDK の `GetTimestamp()` とのオフセットを 10 秒ごとに更新して `CLOCK_MONOTONIC` ナノ秒へ変換
- 再接続: Hub が切れても SDK サーバーは維持し、再接続時にトラッカー情報を再送
- **VIVE Hub と同時に使えません**（ドングルの所有者が競合します）。VIVE Hub を閉じてから起動してください
- `libultimate-tracker.so` は HTC SDK のライセンス対象です。リポジトリには含めず（`.gitignore` 済み）、
  ローカルのビルド用にのみコピーされます。再配布しないでください

> この環境には VUT ドングルが無いため、SDK ライブラリの読み込み・バージョン取得・Hub への接続・
> 起動失敗時のエラー処理までを確認しています。実機でのトラッカー認識は未検証です。

## テスト

- `TrackerHub.Protocol.Tests` … フレーム、Pose バイナリ、全 CBOR メッセージのラウンドトリップ、既定値・未知フィールド
- `TrackerHub.Core.Tests` … 変換、ソルバ（既知変換の復元・マウント回転の吸収・縮退の拒否など）、
  較正マネージャ（片側較正・連続較正・キャンセル永続化・不連続検出）、レジストリ、設定、状態保存、
  Hub の e2e（バックエンド→コンシューマ、較正の通し、有効/無効・ロール・電源、不正ハンドシェイク、
  切断時の状態更新、FakeBackend + HubClient、スーパーバイザの停止）
- `TrackerHub.Interop.Tests` … Rust 版ゴールデンフレームとのバイト一致・デコード、Rust 版 JSON の読み込み
- `TrackerHub.Gui.Tests` … Avalonia ヘッドレス上で実際に `MainWindow` を開き、FakeBackend → Hub → GUI の
  表示更新（各パネル VM）・較正コマンド・キャンセル・ロール変更・有効/無効・サンプル数のクランプと保存を確認

## 既知の制約

- Linux 専用です（Windows / macOS 非対応）
- TUI ダッシュボードはありません
- VUT バックエンドの実機検証は未実施です（SDK の起動にはドングルが必要）
- GUI の表示言語は英語のみです

## ライセンス

GPL-3.0-or-later（[`COPYING`](COPYING)）。HTC SDK は別ライセンスであり、このリポジトリには含まれません。
