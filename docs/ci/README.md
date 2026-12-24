# Shionji の CI とリリース

Windows でのテストと ZIP の作成を PR ごとに検証する。配布時は同じワークフローに公開版を渡して ZIP を作成し、別のジョブから GitHub Release に添付する。

## 他リポジトリからの起動

外部の定期処理は Actions の書き込み権限で [release.yml](../../.github/workflows/release.yml) に workflow_dispatch を送る。ref は main、実行時刻は呼び出し元で管理する。

| mode | 動作 |
| --- | --- |
| check | 前回の安定版と起動時の main を比較する。ZIP の作成や公開は行わない |
| weekly | 同じ判定で候補があれば、次の patch 版をビルドして公開する。公開直前に main が進んでいれば見送る |

呼び出し元は実行 ID で終了状態を確認する。成功時の成果物は初回が release-result-1 であり、末尾は再実行の試行番号に応じて変わる。保存期間は 14 日間である。result.json に mode、sha、previous、version、decision、reason、url を記録する。candidate は候補、published は公開完了を表す。配布する ZIP は別の成果物である。

## リポジトリ内の CI

[CI](../../.github/workflows/test.yml) の test ジョブは pull_request、main への push、公開元からの workflow_call で起動する。[Renovate](../../renovate.json) の PR も同じ検査を受ける。

| 起動元 | version の指定 | ZIP の用途 |
| --- | --- | --- |
| PR、main への push | v0.0.0 | パッケージの検証。GitHub Release は作成しない |
| release-publish.yml | 判定済みのタグ形式の版 | 公開ジョブに渡す配布物 |

Windows 2025 ランナーに [global.json](../../global.json) で指定した .NET SDK を用意する。リリース処理の Python テストと [ソリューションのテスト](../development/test.md) を実行し、.NET のテストが 1 件以上あることを確認する。

[package.ps1](../../.github/release/package.ps1) は版の先頭の v を除いて dotnet publish に渡す。Shionji.exe の製品バージョンと ZIP 内の必須ファイルを検査する。CI は ZIP と checksums.txt を 14 日間保存する。実行 ID が 12345 の場合、成果物名は distribution-12345 になる。

## リポジトリ内での公開

1. [release.yml](../../.github/workflows/release.yml) の plan ジョブが起動条件を検証し、Ubuntu 上で履歴を調べる。[依存更新の判定](../../.github/release/impact.py) では global.json の SDK と src、tests 配下のプロジェクトの PackageReference を比較する。テスト用の依存更新も候補になる。テストコードだけの変更は skipped、対応環境やビルド設定の変更、互換性を確認できない更新は manual になる。
2. 判定が candidate で mode が check 以外の場合、[release-publish.yml](../../.github/workflows/release-publish.yml) が version を指定して CI を呼び出す。Ubuntu 上の公開ジョブは同じ実行の ZIP とチェックサムを取得し、[配布物を再検証](../../.github/release/publish.py) する。タグと GitHub Release を作成する contents の書き込み権限は公開ジョブで使う。タグ作成後に失敗した場合は、対象 SHA、下書き、ZIP のチェックサムを照合し、不足分だけを手動で復旧する。

個人アカウントからの採番指定、タグの push、配布後の起動確認は [リリース手順](../development/release.md) を参照する。
