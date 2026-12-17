using UnityEditor;
using UnityEngine;

namespace Hidano.MissingReferenceFinder.Editor
{
    /// <summary>
    /// <see cref="MissingReferenceScanner"/> を手動実行するためのウィンドウ。
    /// 現在開いている全シーンを対象に Missing / None の参照を Console に出力する。
    /// </summary>
    public sealed class MissingReferenceFinderWindow : EditorWindow
    {
        [SerializeField] private bool _reportNone = true;
        [SerializeField] private bool _monoBehaviourOnly = true;
        [SerializeField] private bool _includeInactive = true;
        [SerializeField] private bool _checkMaterials = true;

        [MenuItem(MenuPaths.OpenWindow, false, MenuPaths.OpenWindowPriority)]
        private static void Open()
        {
            var window = GetWindow<MissingReferenceFinderWindow>();
            window.titleContent = new GUIContent("Missing Ref Finder");
            window.minSize = new Vector2(320f, 200f);
        }

        private void OnGUI()
        {
            EditorGUILayout.HelpBox(
                "現在開いている全シーンのコンポーネントを走査し、Missing / None の参照を Console に出力します。\n" +
                "UnityEvent の関数参照切れと、マテリアルのテクスチャ参照切れも検出します。\n" +
                "Console のログをクリックすると該当 GameObject (マテリアル) がハイライトされます。",
                MessageType.Info);

            EditorGUILayout.Space();

            _reportNone = EditorGUILayout.ToggleLeft(
                new GUIContent("None も報告する", "OFF の場合は Missing (参照先が消失したもの) のみ報告します。"),
                _reportNone);
            _monoBehaviourOnly = EditorGUILayout.ToggleLeft(
                new GUIContent("MonoBehaviour のみ", "OFF の場合は Renderer や Camera などの組み込みコンポーネントも検査します。"),
                _monoBehaviourOnly);
            _includeInactive = EditorGUILayout.ToggleLeft(
                new GUIContent("非アクティブな GameObject も含める"),
                _includeInactive);
            _checkMaterials = EditorGUILayout.ToggleLeft(
                new GUIContent(
                    "マテリアルのテクスチャも検査する",
                    "コンポーネント (Renderer など) が参照するマテリアルのテクスチャ参照切れを検査します。「MonoBehaviour のみ」の設定に関わらず対象になります。"),
                _checkMaterials);

            EditorGUILayout.Space();

            if (GUILayout.Button("検索してConsoleに出力", GUILayout.Height(32f)))
            {
                Scan();
            }

            EditorGUILayout.Space();

            var buildCheckEnabled = EditorGUILayout.ToggleLeft(
                new GUIContent(
                    "ビルド時に Missing をチェックしてビルドを中止する",
                    "ビルド開始前に Build Settings の各シーンファイルを読み、存在しないアセットへの参照 (Missing) があればビルドを失敗させます。"),
                MissingReferenceBuildCheck.Enabled);
            if (buildCheckEnabled != MissingReferenceBuildCheck.Enabled)
            {
                MissingReferenceBuildCheck.Enabled = buildCheckEnabled;
            }

            using (new EditorGUI.IndentLevelScope())
            using (new EditorGUI.DisabledScope(!buildCheckEnabled))
            {
                var includeResources = EditorGUILayout.ToggleLeft(
                    new GUIContent(
                        "Resources フォルダのアセットも検査する",
                        "Resources フォルダ内のアセット (Editor フォルダ配下を除く) とその依存も、ビルド時チェックの対象にします。"),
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
                            "Include In Build が有効な Addressables グループのアセットとその依存も、ビルド時チェックの対象にします。"),
                        BuildCheckTargets.IncludeAddressables);
                    if (includeAddressables != BuildCheckTargets.IncludeAddressables)
                    {
                        BuildCheckTargets.IncludeAddressables = includeAddressables;
                    }
                }
            }
        }

        private void Scan()
        {
            var options = new MissingReferenceScanner.Options
            {
                ReportNone = _reportNone,
                MonoBehaviourOnly = _monoBehaviourOnly,
                IncludeInactive = _includeInactive,
                CheckMaterials = _checkMaterials,
                ShowProgressBar = true,
            };

            var result = MissingReferenceScanner.ScanLoadedScenes(options);
            Debug.Log(MissingReferenceScanner.FormatSummary("[MissingReferenceFinder]", result, _reportNone));
        }
    }
}
