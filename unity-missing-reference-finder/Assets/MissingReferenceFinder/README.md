# Missing Reference Finder

Unity プロジェクトの Missing 参照 (参照先アセットが消えた参照) を見つけるエディタ拡張です。
あわせて、Timeline 保存時に PlayableDirector の空 Binding を補完する機能も含みます。

- パッケージ名: `com.hidano.missing-reference-finder`
- 対応バージョン: Unity 6000.0 以降

## メニュー

すべての項目は **Tools > Hidano > MissingReferenceFinder** の下にあります。

| メニュー項目 | 内容 |
|---|---|
| Open Window | 開いているシーンを検査するウィンドウを開く |
| Check Missing References On Build | ビルド前チェックの有効 / 無効を切り替える (チェックマーク付き。既定: 有効) |
| Run Pre-Build Missing Reference Check | ビルドせずにビルド前チェックだけを実行する |
| Fill Timeline Binding Entries On Save | Timeline 保存時の Binding 補完の有効 / 無効を切り替える (既定: 有効) |
| Fill Timeline Binding Entries In All Prefabs | Timeline を参照する全 Prefab と開いているシーンに Binding 補完を実行する |

有効 / 無効の設定は EditorPrefs に保存されるため、マシン (ユーザー) ごとの設定です。

## Missing Reference Finder ウィンドウ

現在開いている全シーンのコンポーネントを走査し、Missing / None の参照を Console に出力します。
Console のログをクリックすると、該当 GameObject が Hierarchy 上でハイライトされます。

| オプション | 内容 |
|---|---|
| None も報告する | 未設定 (None) の参照も警告として出力する |
| MonoBehaviour のみ | OFF にすると Renderer や Camera などの組み込みコンポーネントも検査する |
| 非アクティブな GameObject も含める | 非アクティブな GameObject も検査する |

ウィンドウからもビルド前チェックの有効 / 無効を切り替えられます。

## ビルド前チェック

ビルド開始時に、Build Settings で有効になっているシーンと、それらが依存する Prefab のファイル (YAML) を直接読みます。
存在しないアセットの GUID を参照していると Missing としてエラーを出し、ビルドを中止します。
エラーログには「ファイル / GameObject の階層パス / 上から何番目のどのコンポーネントか / フィールド / 対処法」が出ます。

### エラーになるもの (ビルド中止)

| ログ | 内容 |
|---|---|
| `[Missing]` | コンポーネントのフィールド、または Prefab インスタンスのオーバーライド値が、存在しないアセットを参照している |
| `[Missing Script]` | コンポーネントのスクリプトが存在しない。手掛かりとして、保存されているフィールド名も出力する |
| `[Missing Prefab]` | Prefab インスタンスの元 Prefab が存在しない |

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

### 補足

- 対象は Build Settings で有効なシーンと、その依存 Prefab のみです。Resources や Addressables から読み込むだけのアセットは検査しません。
- アセットを削除した直後でも、Editor を再起動せずに検出できます (Unity は削除済みアセットの GUID を再起動まで覚えているため、実在を確認しています)。

## Timeline Binding 補完

Timeline (`.playable`) の保存時に、その Timeline を再生する PlayableDirector の Bindings へ、未登録トラックの空 Binding (値は None) を追加します。

PlayableDirector の Inspector は、Bindings 欄を表示した時点で未登録の出力に空の Binding を作ります。
そのため、トラックを追加した人がその Prefab の Inspector を表示していないと、後で別の人が表示したときに意図しない差分として現れます。
この差分をコミットせずに抱えたまま pull すると、コンフリクト解決時に他の人が設定した Binding を上書きして消す事故につながります。
トラック追加と同じタイミングで空 Binding を作り、同じコミットに含めることでこれを防ぎます。

- 追加は末尾への追加のみです。Prefab インスタンスのオーバーライドが崩れるのを避けるため、既存の Binding の削除や並べ替えはしません。
- Prefab インスタンス上の PlayableDirector は、元 Prefab 側で処理されるため対象外です。
