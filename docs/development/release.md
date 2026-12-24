# リリース

本ドキュメントは、配布物の形態とバージョンを確定させて GitHub Release へ公開するまでを扱う。ビルドの前提は [ビルド](build.md)、テストの実行は [テスト](test.md) を参照。

## 配布形態

インストーラーは作らない。実行に必要なファイル一式を含むフォルダを圧縮して配布する。展開先は任意のフォルダでよく、レジストリと共有フォルダには何も書かない。

同梱するもの、しないものを次に示す。

| 要素 | 扱い |
| --- | --- |
| Windows App SDK | 同梱する (`WindowsAppSDKSelfContained`) |
| .NET ランタイム | 同梱しない。実行環境に .NET Desktop Runtime 10.0 が必要である |
| `session-manager-plugin` | 同梱しない。実行環境で別途導入する |

.NET ランタイムを同梱する場合は publish に `--self-contained` を加える。配布物は 3 割ほど大きくなる。

## リリースワークフロー

[GitHub Actions の構成](../ci/README.md) に、外部からの起動方法、PR の検査、Windows でのパッケージ作成と公開ジョブの関係を示す。

[Release](../../.github/workflows/release.yml) の起動方法に応じて、配布する版が決まる。

| 起動方法 | 採番と公開 |
| --- | --- |
| main で check | 週次判定の結果と候補版を表示する。公開しない |
| main で weekly | テスト用も含め、互換性のある依存更新だけなら、前回の安定版から patch を上げる |
| main で patch、minor、major | 開発者が指定した桁を上げ、下位の桁を 0 にする |
| 新しいバージョンタグの push | タグが示す版を使う。初版やプレリリースを公開するときに使う |

[パッケージ作成処理](../../.github/release/package.ps1) は、確定した版から先頭の v を除き、dotnet publish の Version プロパティに指定する。プロジェクトファイルの Version を事前に書き換える必要はない。出力した Shionji.exe の ProductVersion からビルドメタデータを除いた値が指定した版に一致しなければ、ZIP の作成前に失敗する。

## 手動で公開する手順

1. [デモモードで UI の主要経路](build.md#アプリの実行) と [実 AWS でのスモークテスト](test.md#実-aws-でのスモークテスト) を確認する。
2. Actions の Release で main と check を選び、前回の安定版からの変更と対象 SHA を確認する。
3. 安定版の採番方法を指定する場合は、個人アカウントで main と patch、minor、major のいずれかを選ぶ。初版や指定版の場合は、main の履歴にあるテスト済みコミットに v1.2.0 や v1.2.0-rc.1 の形式で新規タグを付けて push する。
4. GitHub Release 本文のソース SHA とタグの参照先を照合する。プレリリースのタグは GitHub Releases でもプレリリースとして扱う。
5. GitHub Release に添付された ZIP の SHA-256 を checksums.txt と照合する。v1.2.0 の場合、ファイル名は shionji-1.2.0-win-x64.zip になる。ZIP をリポジトリの外へ展開し、Shionji.exe が起動することを確認する。ビルド出力のフォルダでは同梱漏れがあっても周囲のファイルで補われる場合がある。

実行ファイルにはコード署名を付けていないため、実行環境によっては SmartScreen の警告が表示される。変更履歴は GitHub Release の本文に自動生成する。
