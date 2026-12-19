using UnityEditor;
using UnityEngine;

namespace Hidano.MissingReferenceFinder.Editor
{
    /// <summary>
    /// Missing 参照のチェックを手動実行するためのウィンドウ。
    /// - ビルド前チェック: ビルド時と同じ検査 (<see cref="MissingReferenceBuildCheck"/>) をビルドせずに実行する
    /// - マテリアルの修復: Inspector に表示されないプロパティのテクスチャ参照切れを直す (<see cref="MaterialPropertyRepair"/>)
    /// - 開いているシーンの検索: メモリ上のシーンを走査し、None (未設定) も含めて Console に出力する (<see cref="MissingReferenceScanner"/>)
    /// </summary>
    public sealed class MissingReferenceFinderWindow : EditorWindow
    {
        [SerializeField] private bool _reportNone = true;
        [SerializeField] private bool _monoBehaviourOnly = true;
        [SerializeField] private bool _includeInactive = true;
        [SerializeField] private bool _checkMaterials = true;
        [SerializeField] private Vector2 _scrollPosition;

        [MenuItem(MenuPaths.OpenWindow, false, MenuPaths.OpenWindowPriority)]
        private static void Open()
        {
            var window = GetWindow<MissingReferenceFinderWindow>();
            window.titleContent = new GUIContent("Missing Ref Finder");
            window.minSize = new Vector2(360f, 320f);
        }

        private void OnGUI()
        {
            using var scrollView = new EditorGUILayout.ScrollViewScope(_scrollPosition);
            _scrollPosition = scrollView.scrollPosition;

            DrawBuildCheck();
            EditorGUILayout.Space(12f);
            DrawMaterialRepair();
            EditorGUILayout.Space(12f);
            DrawLoadedSceneScan();
        }

        private static void DrawBuildCheck()
        {
            EditorGUILayout.LabelField("ビルド前チェック", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "シーン・Prefab・マテリアルのファイルを読み、存在しないアセットへの参照 (Missing) と UnityEvent の関数参照切れを Console に出力します。\n" +
                "「ビルド対象をチェック」はビルド時と同じ対象・同じ判定です。ここでエラーが 0 件なら、ビルド時のチェックで止まることはありません。",
                MessageType.Info);

            var buildCheckEnabled = EditorGUILayout.ToggleLeft(
                new GUIContent(
                    "ビルド時に Missing をチェックしてビルドを中止する",
                    "ビルド開始前に下の「ビルド対象をチェック」と同じ検査を行い、Missing があればビルドを失敗させます。"),
                MissingReferenceBuildCheck.Enabled);
            if (buildCheckEnabled != MissingReferenceBuildCheck.Enabled)
            {
                MissingReferenceBuildCheck.Enabled = buildCheckEnabled;
            }

            var includeResources = EditorGUILayout.ToggleLeft(
                new GUIContent(
                    "Resources フォルダのアセットも検査する",
                    "Resources フォルダ内のアセット (Editor フォルダ配下を除く) とその依存も、ビルド対象として検査します。"),
                BuildCheckTargets.IncludeResources);
            if (includeResources != BuildCheckTargets.IncludeResources)
            {
                BuildCheckTargets.IncludeResources = includeResources;
            }

            using (new EditorGUI.DisabledScope(!BuildCheckTargets.AddressablesAvailable))
            {
                var includeAddressables = EditorGUILayout.ToggleLeft(
                    new GUIContent(
                        BuildCheckTargets.AddressablesAvailable
                            ? "Addressables のグループも検査する"
                            : "Addressables のグループも検査する (パッケージ未導入)",
                        "Include In Build が有効な Addressables グループのアセットとその依存も、ビルド対象として検査します。"),
                    BuildCheckTargets.IncludeAddressables);
                if (includeAddressables != BuildCheckTargets.IncludeAddressables)
                {
                    BuildCheckTargets.IncludeAddressables = includeAddressables;
                }
            }

            var ignoreRemotePackages = EditorGUILayout.ToggleLeft(
                new GUIContent(
                    "リモートパッケージ内の Missing を無視する",
                    "レジストリ / Git / tarball から取得した、プロジェクト側で編集できないパッケージ (Library/PackageCache) 内のアセットが持つ Missing を報告しません。" +
                    "プロジェクト側のアセットからパッケージ内のアセットへの参照切れは、引き続き報告します。\n" +
                    "ビルド時のチェックと、このウィンドウの全ての検査に適用されます。"),
                PackageAssetUtility.IgnoreRemotePackages);
            if (ignoreRemotePackages != PackageAssetUtility.IgnoreRemotePackages)
            {
                PackageAssetUtility.IgnoreRemotePackages = ignoreRemotePackages;
            }

            EditorGUILayout.Space();

            if (GUILayout.Button(
                    new GUIContent(
                        "ビルド対象をチェック (ビルド時と同じ)",
                        "Build Settings の有効なシーン・Resources・Addressables と、それらが依存するシーン / Prefab / マテリアルを検査します。"),
                    GUILayout.Height(32f)))
            {
                // 保存確認ダイアログや進捗バーを OnGUI の途中で出すとレイアウトが崩れるため、描画の後に実行する
                EditorApplication.delayCall += () => MissingReferenceBuildCheck.RunManually(MissingReferenceBuildCheck.CheckScope.BuildTargets);
            }

            if (GUILayout.Button(
                    new GUIContent(
                        "プロジェクト内の全 Scene / Prefab をチェック",
                        "Build Settings への登録に関係なく、Assets 配下 (と編集できるパッケージ内) の全シーン・全 Prefab と、それらが依存する Prefab / マテリアルを検査します。")))
            {
                EditorApplication.delayCall += () => MissingReferenceBuildCheck.RunManually(MissingReferenceBuildCheck.CheckScope.AllScenesAndPrefabs);
            }

            if (GUILayout.Button(
                    new GUIContent(
                        "Build Settings のシーン一覧を開く",
                        "ビルド対象のシーンを設定する画面 (Unity 6 では Build Profiles の Scene List) を開きます。")))
            {
                EditorApplication.delayCall += BuildPlayerWindow.ShowBuildPlayerWindow;
            }
        }

        private static void DrawMaterialRepair()
        {
            EditorGUILayout.LabelField("マテリアルの修復", EditorStyles.boldLabel);
            if (GUILayout.Button(
                    new GUIContent(
                        MissingReferenceBuildCheck.MaterialRepairButtonLabel,
                        "Inspector からは直せない、マテリアルのテクスチャ参照切れを修復します (Assets 配下と編集できるパッケージ内の全マテリアルが対象)。\n" +
                        "・現在のシェーダーが使わないプロパティ: Unity の Remove Unused Properties で削除\n" +
                        "・Inspector 非表示 (HideInInspector) のプロパティ: 参照を None に変更\n" +
                        "実行前に対象の件数を確認できます。")))
            {
                EditorApplication.delayCall += MaterialPropertyRepair.RunInteractive;
            }
        }

        private void DrawLoadedSceneScan()
        {
            EditorGUILayout.LabelField("開いているシーンの検索 (None も報告)", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "現在開いている全シーンをメモリ上で走査し、Missing に加えて None (未設定) の参照も Console に出力します。\n" +
                "Console のログをクリックすると該当 GameObject (マテリアル) がハイライトされます。\n" +
                "開いていないシーンや Prefab アセットは対象外です。ビルドできるかの確認には、上の「ビルド対象をチェック」を使ってください。",
                MessageType.None);

            _reportNone = EditorGUILayout.ToggleLeft(
                new GUIContent("None も報告する", "OFF の場合は Missing (参照先が消失したもの) のみ報告します。"),
                _reportNone);
            using (new EditorGUI.IndentLevelScope())
            using (new EditorGUI.DisabledScope(!_reportNone))
            {
                _monoBehaviourOnly = EditorGUILayout.ToggleLeft(
                    new GUIContent(
                        "None の報告は MonoBehaviour のみ",
                        "OFF の場合は Renderer や Camera などの組み込みコンポーネントの None も報告します。\n" +
                        "Missing はビルド時のチェックと同じく、この設定に関わらず全コンポーネントで報告します。"),
                    _monoBehaviourOnly);
            }

            _includeInactive = EditorGUILayout.ToggleLeft(
                new GUIContent("非アクティブな GameObject も含める"),
                _includeInactive);
            _checkMaterials = EditorGUILayout.ToggleLeft(
                new GUIContent(
                    "マテリアルのテクスチャも検査する",
                    "コンポーネント (Renderer など) が参照するマテリアルのテクスチャ参照切れを検査します。"),
                _checkMaterials);

            EditorGUILayout.Space();

            if (GUILayout.Button("開いているシーンを検索して Console に出力", GUILayout.Height(24f)))
            {
                EditorApplication.delayCall += Scan;
            }
        }

        private void Scan()
        {
            PackageAssetUtility.ClearCache();
            var options = new MissingReferenceScanner.Options
            {
                ReportNone = _reportNone,
                MonoBehaviourOnly = _monoBehaviourOnly,
                IncludeInactive = _includeInactive,
                CheckMaterials = _checkMaterials,
                IgnoreRemotePackages = PackageAssetUtility.IgnoreRemotePackages,
                ShowProgressBar = true,
            };

            var result = MissingReferenceScanner.ScanLoadedScenes(options);
            Debug.Log(MissingReferenceScanner.FormatSummary("[MissingReferenceFinder]", result, _reportNone));
        }
    }
}
