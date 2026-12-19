# Missing Reference Finder

Unity プロジェクトの Missing 参照 (参照先アセットが消えた参照) を見つけるエディタ拡張です。
あわせて、Timeline 保存時に PlayableDirector の空 Binding を補完する機能も含みます。

- パッケージ名: `com.hidano.missing-reference-finder`
- 対応バージョン: Unity 6000.0 以降

## メニュー

すべての項目は **Tools > Hidano > MissingReferenceFinder** の下にあります。

| メニュー項目 | 内容 |
|---|---|
| Open Window | チェックの実行と設定をまとめたウィンドウを開く |
| Check Missing References On Build | ビルド前チェックの有効 / 無効を切り替える (チェックマーク付き。既定: 有効) |
| Run Pre-Build Missing Reference Check | ビルドせずにビルド前チェックだけを実行する (ウィンドウの「ビルド対象をチェック」と同じ) |
| Check All Scenes And Prefabs In Project | Build Settings に関係なく、プロジェクト内の全シーン・全 Prefab を検査する |
| Repair Hidden Material Texture References | Inspector に表示されないマテリアルのテクスチャ参照切れを修復する |
| Fill Timeline Binding Entries On Save | Timeline 保存時の Binding 補完の有効 / 無効を切り替える (既定: 有効) |
| Fill Timeline Binding Entries In All Prefabs | Timeline を参照する全 Prefab と開いているシーンに Binding 補完を実行する |

有効 / 無効の設定は EditorPrefs に保存されるため、マシン (ユーザー) ごとの設定です。

## Missing Reference Finder ウィンドウ

### ビルド前チェック

| ボタン | 内容 |
|---|---|
| ビルド対象をチェック (ビルド時と同じ) | ビルド時と同じ対象・同じ判定で検査する。ここでエラーが 0 件なら、ビルド時のチェックで止まることはない |
| プロジェクト内の全 Scene / Prefab をチェック | Build Settings への登録に関係なく、`Assets` 配下 (と編集できるパッケージ内) の全シーン・全 Prefab と、それらが依存する Prefab・マテリアルを検査する |
| Build Settings のシーン一覧を開く | ビルド対象のシーンを設定する画面 (Unity 6 では Build Profiles の Scene List) を開く |

どちらのチェックもファイルを読んで検査するため、実行前に未保存のシーン (確認ダイアログあり) とアセットを保存します。
判定の内容は「[ビルド前チェック](#ビルド前チェック-1)」を参照してください。

| オプション | 内容 |
|---|---|
| ビルド時に Missing をチェックしてビルドを中止する | ビルド前チェックの有効 / 無効 (既定: 有効) |
| Resources フォルダのアセットも検査する | Resources をビルド対象として検査する (既定: 有効) |
| Addressables のグループも検査する | Addressables をビルド対象として検査する (既定: 有効) |
| リモートパッケージ内の Missing を無視する | 下記参照 (既定: 無効) |

#### リモートパッケージ内の Missing を無視する

レジストリ / Git / tarball から取得したパッケージと組み込みパッケージ (`Library/PackageCache` に展開され、プロジェクト側で編集できないもの) の中のアセットが持つ Missing を報告しません。
`Packages` フォルダに置いたパッケージ (Embedded) と、`file:` でフォルダを参照しているパッケージ (Local) は編集できるので、この設定に関係なく検査します。

- ビルド時のチェックと、ウィンドウの全ての検査に適用されます。
- プロジェクト側のシーン・Prefab からパッケージ内のアセットへの参照切れは、プロジェクト側の問題なので引き続き報告します。
- 開いているシーンの検索では、パッケージ内の Prefab のインスタンスが元 Prefab から引き継いだ値と、パッケージ内のマテリアルが対象です。シーン上で設定した値 (オーバーライド) は報告します。

### マテリアルの修復

「Inspector に表示されないテクスチャ参照切れを修復」は、Inspector からは直せないマテリアルのテクスチャ参照切れを修復します。
対象は `Assets` 配下と編集できるパッケージ内の全マテリアル (`.mat`) で、実行前に件数を確認するダイアログが出ます。

| 対象 | 修復内容 |
|---|---|
| 現在のシェーダーが使わないプロパティ (シェーダーを切り替える前の値が残ったもの) | Unity の Remove Unused Properties (マテリアルの Inspector 右上のメニューにある機能) を実行する。そのマテリアルの未使用プロパティは、テクスチャ以外も含めて全て削除される |
| シェーダーにはあるが Inspector 非表示 (`[HideInInspector]`) のプロパティ (URP の `_MainTex` など) | 参照を None にする |

Inspector に表示されるプロパティの参照切れは、正しいテクスチャを人が選ぶ必要があるため修復しません。

### 開いているシーンの検索 (None も報告)

現在開いている全シーンのコンポーネントをメモリ上で走査し、Missing / None の参照を Console に出力します。
あわせて、UnityEvent の関数参照切れと、コンポーネントが参照するマテリアルのテクスチャ参照切れも検出します。
Console のログをクリックすると、該当 GameObject (マテリアルの場合はマテリアル) がハイライトされます。

開いていないシーンや Prefab アセットは対象外です。ビルドできるかどうかの確認には「ビルド対象をチェック」を使ってください。

| オプション | 内容 |
|---|---|
| None も報告する | 未設定 (None) の参照と、関数が未設定 (No Function) の UnityEvent の呼び出しも警告として出力する |
| None の報告は MonoBehaviour のみ | OFF にすると Renderer や Camera などの組み込みコンポーネントの None も報告する。Missing はビルド前チェックと同じく、この設定に関係なく全コンポーネントで報告する |
| 非アクティブな GameObject も含める | 非アクティブな GameObject も検査する |
| マテリアルのテクスチャも検査する | Renderer などが参照するマテリアルのテクスチャ参照切れを検査する |

## ビルド前チェック

ビルド開始時に、次の起点とそれらが依存するシーン・Prefab・マテリアルのファイル (YAML) を直接読みます。

| 起点 | 内容 |
|---|---|
| Build Settings | 有効になっているシーン |
| Resources | `Assets` 配下の `Resources` フォルダ内のアセット (`Editor` フォルダ配下を除く) |
| Addressables | Include In Build が有効なグループのエントリ (フォルダエントリは中のアセットに展開)。`com.unity.addressables` が入っている場合のみ |

Resources と Addressables は、ウィンドウのチェックボックスで対象から外せます (既定: 対象にする)。
ログの「使用元」には、どの起点から辿ったファイルか (シーン名 / `Resources` / `Addressables: グループ名`) が出ます。

依存を辿った先がパッケージ内のファイルでも検査します。編集できないパッケージの Missing でビルドが止まる場合は、
ウィンドウの「リモートパッケージ内の Missing を無視する」を有効にしてください。

ウィンドウの「ビルド対象をチェック」とメニューの Run Pre-Build Missing Reference Check は、ビルド時と同じ処理を同じ設定で実行します。

存在しないアセットの GUID を参照していたり、UnityEvent の呼び出し先の関数が存在しなかったりすると、エラーを出してビルドを中止します。
エラーログには「ファイル / GameObject の階層パス / 上から何番目のどのコンポーネントか / フィールド / 対処法」が出ます。

### エラーになるもの (ビルド中止)

| ログ | 内容 |
|---|---|
| `[Missing]` | コンポーネントのフィールド、または Prefab インスタンスのオーバーライド値が、存在しないアセットを参照している |
| `[Missing Script]` | コンポーネントのスクリプトが存在しない。手掛かりとして、保存されているフィールド名も出力する |
| `[Missing Prefab]` | Prefab インスタンスの元 Prefab が存在しない |
| `[Missing Function]` | UnityEvent の呼び出し先の関数が存在しない (Inspector で `<Missing 型名.関数名>` と表示されるもの)。関数名の変更・削除や引数の型の変更で起きる |
| `[Missing Texture]` | マテリアルのテクスチャが存在しないアセットを参照している。Inspector 非表示 (`[HideInInspector]`) のプロパティの場合は、ウィンドウの「マテリアルの修復」で直せる |

`[Missing Function]` は、呼び出しのモード (引数なし / int / float / string / bool / Object / Dynamic) から求めた引数の型で関数を探して判定します。Unity が実行時に関数を探すときと同じ方法です。
Prefab インスタンスで呼び出しを上書きしている場合は、元 Prefab の値と合わせた最終的な呼び出しを検査します。
呼び出し先の型やイベントの型を特定できない場合は、誤検出を避けるため報告しません。

### 警告のみのもの (ビルドは継続)

Prefab インスタンスのオーバーライドのうち、Unity に適用されないもの (Inspector にも表示されないもの) は `[Unused Override]` の警告にします。
参照先のアセットが消えていても、ビルド結果や実行時の挙動には影響しないためです。

| 理由 | 発生する場面 | Remove Unused Overrides の効果 |
|---|---|---|
| 存在しないプロパティ | コンポーネントのフィールド名の変更・削除 (例: Cinemachine 3 の `FocusTarget` → `m_FocusTarget`) | オーバーライドが削除される |
| 元 Prefab から削除された対象 | 元 Prefab 側でコンポーネント / GameObject を削除した | オーバーライドが削除される |
| インスタンス側で削除したコンポーネント | オーバーライドを設定した後、インスタンスで Remove Component した | オーバーライドは残るが、参照が None に置き換わり警告は消える |
| インスタンス側で削除した GameObject | オーバーライドを設定した後、インスタンスで GameObject (またはその親) を削除した | オーバーライドは残るが、参照が None に置き換わり警告は消える |

Remove Unused Overrides は、Hierarchy で Prefab インスタンスのルートを右クリック → **Prefab > Remove Unused Overrides** で実行できます
(Remove Unused Overrides の効果は Unity 6000.0 で確認)。

次の場合は判定できないため、安全側に倒して Missing (エラー) として扱います。

- 元 Prefab を読み込めない
- 元 Prefab に Missing Script のコンポーネントが含まれている
- `[SerializeReference]` のフィールド (`managedReferences`) へのオーバーライド

マテリアルのうち、現在のシェーダーが使わないプロパティ (シェーダーを切り替える前の値が残ったもの) のテクスチャ参照切れは `[Unused Material Property]` の警告にします。
Inspector に表示されず描画にも使われないためです。消したい場合は、ウィンドウの「マテリアルの修復」か、マテリアルの Inspector 右上のメニュー → **Remove Unused Properties...** を実行してください。

### 補足

- ファイルを読んで検査するのはシーン・Prefab・マテリアルです。ScriptableObject (`.asset`) 自体の中身や、モデルに埋め込まれたマテリアルは検査しません (それらが参照する Prefab・マテリアルは検査します)。
- パッケージ内の Resources フォルダと、AssetBundle を直接ビルドする場合のアセットは対象外です。
- アセットを削除した直後でも、Editor を再起動せずに検出できます (Unity は削除済みアセットの GUID を再起動まで覚えているため、実在を確認しています)。

## Timeline Binding 補完

Timeline (`.playable`) の保存時に、その Timeline を再生する PlayableDirector の Bindings へ、未登録トラックの空 Binding (値は None) を追加します。

PlayableDirector の Inspector は、Bindings 欄を表示した時点で未登録の出力に空の Binding を作ります。
そのため、トラックを追加した人がその Prefab の Inspector を表示していないと、後で別の人が表示したときに意図しない差分として現れます。
この差分をコミットせずに抱えたまま pull すると、コンフリクト解決時に他の人が設定した Binding を上書きして消す事故につながります。
トラック追加と同じタイミングで空 Binding を作り、同じコミットに含めることでこれを防ぎます。

- 追加は末尾への追加のみです。Prefab インスタンスのオーバーライドが崩れるのを避けるため、既存の Binding の削除や並べ替えはしません。
- Prefab インスタンス上の PlayableDirector は、元 Prefab 側で処理されるため対象外です。
