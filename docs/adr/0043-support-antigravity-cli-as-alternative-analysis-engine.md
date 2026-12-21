# ADR-0043. 解析エンジンに Google Antigravity CLI（`agy`）を切り替え式で追加する

- 状態: **実装済み**（2026-12-22 承認・実装、ビルドおよび単体テスト 402 件成功。実物フレームでの通し解析と画面目視は未了）
- 日付: 2026-12-22
- 関わる要件: `implementation-prompt.md` 5.3 / 5.4 / D-03 / D-05 / D-07 / D-08
- 関わる決定: [ADR-0006](0006-restrict-claude-tools-three-ways.md)（ツールの絞り方）/
  [ADR-0007](0007-issue-our-own-session-id.md)（セッション ID と `--resume`）/
  [ADR-0011](0011-isolate-claude-invocation-in-analysis-project.md)（外部起動の隔離）/
  [ADR-0012](0012-read-result-from-structured-output.md)（構造化出力の読み取り）/
  [ADR-0013](0013-surface-claude-transcript-location.md)（会話履歴の明示）/
  [ADR-0014](0014-copy-analyzer-into-session-folder.md)（`analyzer/` の複製）/
  [ADR-0029](0029-first-run-setup-checks-but-never-installs.md)（初回セットアップ）/
  [ADR-0038](0038-send-the-prompt-over-stdin-not-as-an-argument.md)（標準入力渡し）/
  [ADR-0040](0040-look-up-streaming-availability-on-demand-per-candidate.md)（配信先の調査）

## 背景

利用者からの依頼。

> 現状は Claude しか対応していない。Google Antigravity（Gemini Neon）対応に切り替え式でできるか。

`implementation-prompt.md` は解析エンジンを Claude Code（`claude -p`）のみとしている。
また D-08 は「外部送信は Claude Code と、利用者が明示的に有効化した Web Detection だけ」と定めている。
**外部送信先を増やし、アーキテクチャを拡張する変更**のため ADR を起こす。

### 開発機の Antigravity CLI（`agy` 1.6.1）で実測したこと（2026-12-22）

設計を決める前に、開発機に入っている `agy.exe`（`%LOCALAPPDATA%\agy\bin\agy.exe`・版 `1.6.1`）と
公式スキーマ（`https://antigravity.google/schemas/v1/settings.json`）および
公式ドキュメント（`headless.md` / `permissions.md`）を確かめた。

| 項目 | 実測で分かったこと |
|---|---|
| 実行ファイル | `%LOCALAPPDATA%\agy\bin\agy.exe`（ネイティブ `.exe`） |
| モデル一覧（`agy models`） | `gemini-4-neon-high`（Gemini Neon (High)）、`gemini-4-neon-xhigh`、`gemini-4-neon-medium`、`gemini-4-neon-low` ほか |
| 標準入力でのプロンプト渡し | `-p` は引数必須フラグで `stdin` だけでは動かない（`flag needs an argument: -p`）。代わりに **`--input-format stream-json --output-format stream-json`** で `stdin` から 1 行 JSON（`{"event":"user","message":{"content":"..."}}`）を送り、`stdin` を閉じると完了して終了コード 0 で返る |
| 構造化出力（`--json-schema`） | **スキーマファイルのパスを直接受け付ける。** 最終行 `{"event":"result","result":{...}}` の `structured_output` にパース済みオブジェクト、`response` にテキストが入る。実測では `response` に中間テキストと JSON が連結された（`"ok=true\n{\"ok\":true}\n"`）ため、**`structured_output` を第一に読む必要がある** |
| 会話の継続（`--conversation`） | 初回応答の `result.conversation_id` を `--conversation <id>` に渡して `stream-json` で再実行すると、`step_index` が続きから進み `cache_read_tokens` も効いた |
| 権限の絞り込み（`--settings`） | ディスクに保存しないセッション限定の `settings.json` をファイルパスまたはインライン JSON で渡せる。`permissions.allow` / `permissions.deny` は `^(command\|read_file\|write_file\|read_url\|execute_url\|mcp\|unsandboxed)\(.*\)$` の形式で、**Deny > Ask > Allow** があらゆるモードより優先される。`init` イベントで `permission_mode: "request-review"` が反映されることを確認 |
| ターン数上限 | **`--max-turns` は存在しない。** 代わりにタイムアウト上限 `--print-timeout` がある |
| 事前セッション ID 発番 | **`--session-id` は存在しない。** 初回応答の `conversation_id` を受け取って引き継ぐ形になる |
| カスタマイズの置き場 | 作業ディレクトリの `GEMINI.md`（または `AGENTS.md`）と `.agents/skills/<name>/SKILL.md` |

## 決定

### 1. 解析エンジンを切り替え式にし、既定は `Claude` のまま保つ

`NutLensSettings` に解析エンジンの選択と Antigravity 用の設定を足す。

- `AnalysisProvider`：`Claude`（既定） / `Antigravity`
- `AntigravitySettings`：
  - `ExecutablePath`（`null` なら自動探索：`%LOCALAPPDATA%\agy\bin\agy.exe` → `PATH` 上の `agy.exe` / `agy.cmd` / `agy`）
  - `Model`（既定 `"gemini-4-neon-high"`。自由入力可。D-05：新モデル追加にアプリ更新を要しない）
  - `TimeoutSeconds`（本体のタイムアウト秒数。既定 `300`、範囲 `30〜1800`）
  - `AvailabilityTimeoutSeconds`（配信先調査のタイムアウト秒数。既定 `180`、範囲 `30〜900`）

既存の項目の意味は変わらないため、`NutLensSettings.CurrentVersion`（`2`）は上げない。
D-08 の外部送信先は「**利用者が選択した解析エンジン（Claude Code または Antigravity CLI）** と、明示的に有効化した Web Detection」とする。

### 2. `agy` の起動は `stream-json` で `stdin` からプロンプトを渡す（ADR-0038 準拠）

OCR や文字起こしなど画面に映っていた任意の文字列をコマンドライン引数に載せない。
起動引数は `ProcessStartInfo.ArgumentList` に積み、プロンプト本文は `stdin` に
UTF-8（BOM なし）1 行の NDJSON として書き込んで閉じる。

```
agy
  --input-format stream-json
  --output-format stream-json
  --model <設定のモデル名>
  --json-schema <セッションフォルダ内のスキーマファイルパス>
  --settings <セッションフォルダ内の一時権限設定ファイルパス>
  --disable-slash-commands
  --print-timeout <秒数>s
  [--conversation <前回の conversation_id>]   ← 再調査・配信先調査のときのみ
```

```
stdin ← {"event":"user","message":{"content":"<プロンプト本文>"}}  …… 書いてすぐ Close()
```

- `--disable-slash-commands` を付け、先頭が `/` で始まるプロンプトをコマンドとして誤解釈させない
- `--max-turns` が無い代わりに `--print-timeout` で実行時間を打ち切る
- 外部プロセスの起動は引き続き `NutLens.Analysis` に閉じる（ADR-0011）

### 3. ツール権限は `--settings` でセッション限定に絞り、書き込みとシェルを拒否する（ADR-0006 相当）

`--dangerously-skip-permissions` は使わない。
セッションフォルダに一時設定 JSON（`agy-settings.json`、一時データとしてセッション削除時に一緒に消える）を書き、`--settings` に渡す。

共通で `agentMode: ""`、`toolPermission: "request-review"`、`allowNonWorkspaceAccess: false` を固定する。

| 用途 | `permissions.allow` | `permissions.deny` |
|---|---|---|
| 本体の解析 | `["read_url(*)"]` | `["command(*)", "write_file(*)", "execute_url(*)", "mcp(*)"]` |
| 配信先の調査（F-29） | `["read_url(*)"]` | `["read_file(*)", "command(*)", "write_file(*)", "execute_url(*)", "mcp(*)"]` |
| 疎通確認（セットアップ） | `[]` | `["read_file(*)", "write_file(*)", "command(*)", "read_url(*)", "execute_url(*)", "mcp(*)"]` |

- 作業ディレクトリ（セッションフォルダ）内のファイル読み取りは `request-review` の既定で許可され、外部ファイルの読み取りは `allowNonWorkspaceAccess: false` によりヘッドレスで自動拒否される
- 配信先の調査ではファイル読み取りも不要なので `read_file(*)` を `deny` に足す（ADR-0040 決定 8 と同じ）
- `Deny` は `Ask` / `Allow` やグローバル設定より常に優先されるため、利用者の `~/.gemini/antigravity-cli/settings.json` の許可設定より安全側に倒れる

### 4. 再開用の会話 ID は実行結果から回収して引き継ぐ

- Claude Code は引き続き自前発番の `SessionId` を `--session-id` / `--resume` に渡す（ADR-0007 を維持）
- Antigravity は初回実行の `result.conversation_id`（無ければ `init.conversation_id`）を
  `AnalysisRunInfo.ConversationId` に保持し、再調査（F-27）と配信先調査（F-29）の起動時に
  `--conversation <ConversationId>` として渡す
- `IAnalysisEngine` はエンジン共通の呼び出し契約とし、合成ルート（`App.xaml.cs`）で
  設定の `AnalysisProvider` に応じて `ClaudeCliAnalysisEngine` / `AntigravityCliAnalysisEngine` へ振り分ける

### 5. `stream-json` の出力は生ログを残しつつ、最終 `result` イベントを読む（ADR-0012 準拠）

- 標準出力・標準エラーはそのまま `agy.log`（セッションフォルダ内の一時ファイル）へ記録する
- `AnalysisResultParser` / `AvailabilityResultParser` は、Claude Code の単一 JSON と
  Antigravity の NDJSON（`event == "result"` の `result` オブジェクト）の両方を読めるようにする
- 結果の取り出しは `structured_output` を第一、`result` / `response`（文字列）を予備とする
- 失敗の判定は「終了コード != 0」「`status != "SUCCESS"`」「`error` が非空」を見る。
  失敗しても生の出力（`RawOutput`）を持ち続ける
- `CostUsd` は Antigravity の出力に含まれないため `null` とし、`Turns` に `num_turns` を入れる

### 6. `analyzer/` に Antigravity 用のルールとスキルを併置する（ADR-0014 準拠）

既存の `CLAUDE.md` / `.claude/skills/identify-movie/SKILL.md` は変えず、以下を追加する。

```
analyzer/
  CLAUDE.md
  GEMINI.md                                    ← Antigravity 用の役割・禁止事項
  prompt-template.md                           ← エンジン名に依存しない表現に微調整
  availability-prompt.md
  schema/result.schema.json
  schema/availability.schema.json
  .claude/skills/identify-movie/SKILL.md
  .agents/skills/identify-movie/SKILL.md       ← Antigravity 用の手順（ツール名を合わせる）
```

- 「顔から人物を特定しない」「事実と推測を分ける」などの規則は `CLAUDE.md` と同じ内容にする
- 既存の編集用 `%LOCALAPPDATA%\NutLens\analyzer\` を持つ利用者が Claude Code で落ちないよう、
  `GEMINI.md` と `.agents/skills/identify-movie/SKILL.md` は `AnalyzerTemplateDeployer` の必須検査に含めない（ADR-0040 決定 4 と同じ考え方）。
  Antigravity 実行時にセッションフォルダへ無ければ同梱版から補うか、分かりやすいエラーにする

### 7. 設定画面・初回セットアップ・結果画面の案内を両エンジン対応にする

- **設定画面**：解析エンジンの選択（Claude Code / Antigravity）と、Antigravity の実行パス・モデル名（主要モデル候補＋自由入力）・タイムアウトを設定できるようにする
- **初回セットアップ（D-03 / ADR-0029）**：画面上で解析エンジンを切り替えられるようにし、
  選択中のエンジンに対してインストール確認（`--version`、利用枠を使わない）と
  疎通確認（押したときだけ利用枠を使う）を行う。これにより Claude Code を入れていない利用者も Antigravity だけで完了できる
- **結果画面のデータ案内（ADR-0013）**：Claude Code 選択時は従来どおり `.jsonl` の場所を表示し、
  Antigravity 選択時は会話履歴が Antigravity CLI 側に残ることと `agy conversations` での管理・削除方法を案内する
- **`SECURITY.md` / `README.md`**：外部送信先一覧に「Antigravity CLI（設定で選んだ場合）」を追記する

## 影響

### 足すもの

| 場所 | 内容 |
|---|---|
| `NutLens.Core/Settings/` | `AnalysisProvider` 列挙型、`AntigravitySettings` |
| `NutLens.Core/Analysis/` | `Antigravity` 向けの起動情報（`Provider`, `Model`, `Timeout`, `ConversationId`, `SchemaPath` 等）とパーサーの `stream-json` 対応 |
| `NutLens.Analysis/` | `AntigravityCliLocator`、`AntigravityCliAnalysisEngine`、`AntigravityUsabilityProbe`、`RoutingAnalysisEngine`（または合成ルートでの振り分け） |
| `analyzer/` | `GEMINI.md`、`.agents/skills/identify-movie/SKILL.md` |
| `NutLens.App/` | 設定画面・初回セットアップ画面・プロンプト確認画面・結果画面のエンジン切替と文言（`Strings.resx`） |
| `tools/NutLens.CaptureProbe/` | `--env` や `--analyze` で Antigravity を確かめられる経路 |
| `docs/` / `README.md` / `SECURITY.md` | `03-detailed-analysis.md`、`00-traceability.md`、外部送信先の説明 |

### 変えないもの

- 既存の Claude Code 経路の既定値・引数・`CLAUDE.md`・`settings.json` の後方互換
- 一時データの削除方針（5.5：`agy.log` と `agy-settings.json` もセッションフォルダに置き、同じタイミングで完全に消す）
- 人物特定を行わない原則（`GEMINI.md` / `.agents/skills` にも同一の禁止事項を記載）

## 宿題

- **実物のフレーム JPEG を `agy` の `view_file` がマルチモーダルに読めることの実測**（今回確かめたのは最小プロンプト `ok=true` のみ）
- **`analyzer/schema/result.schema.json` と `availability.schema.json` 本番スキーマが `agy --json-schema` をそのまま通ることの確認**
- **`permissions.deny`（`write_file(*)` / `command(*)`）がヘッドレス実行で確実にブロックすることの実測**
- **実物のフリップ動画での本体の解析・再調査（F-27）・配信先調査（F-29）の通し確認**（所要時間・トークン量・タイムアウト既定値 300s / 180s の妥当性）
- **Antigravity CLI の会話履歴の保存先と、読み取った画像の残り方・削除手順（`agy conversations`）の実測**
- **設定画面・初回セットアップ画面・結果画面での切替 UI の目視確認**

## 却下した案

| 案 | 却下の理由 |
|---|---|
| Gemini API（REST / SDK）を直接呼ぶ | API キーの取得・保管（資格情報マネージャー）と従量課金が必須になり、「利用者自身の CLI アカウントと Web 検索エージェントを使う」NutLens の前提と食い違う。さらに自前で Web 検索・ページ取得・複数ターンの調査ループを実装する必要が出る |
| Claude Code を外して Antigravity 専用に置き換える | 既存の Claude Code 利用者が更新後に使えなくなる |
| `agy -p "<プロンプト>"` でコマンドライン引数渡しにする | OCR や文字起こしなど画面に映っていた任意の文字列を引数に載せることになり ADR-0038 の安全方針に反する。Windows のコマンドライン長上限（32,767 文字）にも当たる |
| `--dangerously-skip-permissions` でツール確認を省く | ファイル書き込みやシェル実行まで全面許可してしまい、5.4 / ADR-0006 の安全要件の真逆になる |
| `-p` に短い固定文だけ渡し、`prompt.md` をツールで読ませる | 毎回ファイル読み取りに 1 ターン余計にかかり、再調査や配信先調査でも都度ファイル書き出しが増える。`--input-format stream-json` なら Claude の `stdin` 渡しと対称な 1 経路で済む |
| モデル名をコード上の固定列挙型にする | Antigravity のモデル一覧は更新頻度が高い。文字列として設定に持ち、UI で候補提示＋自由入力を許せば、新モデル追加時にアプリ更新を待たずに使える（D-05） |
