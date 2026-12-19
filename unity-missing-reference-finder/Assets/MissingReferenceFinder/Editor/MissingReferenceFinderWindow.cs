using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace Hidano.MissingReferenceFinder.Editor
{
    /// <summary>
    /// Missing 参照のチェックと修復を手動で行うためのウィンドウ。
    /// - チェック: 開いているシーン、またはプロジェクト全体を、ビルド時と同じ判定で検査する (<see cref="MissingReferenceBuildCheck"/>)
    /// - ビルド時のチェック: ビルド開始時の検査の設定
    /// - マテリアルのテクスチャ参照切れ: 存在しなくなったテクスチャごとに、置き換えるか None にする (<see cref="MaterialPropertyRepair"/>)
    /// </summary>
    public sealed class MissingReferenceFinderWindow : EditorWindow
    {
        private const float CheckButtonHeight = 32f;
        private const float RowButtonWidth = 84f;

        [SerializeField] private Vector2 _scrollPosition;

        /// <summary>マテリアルの検索結果。アセットの状態は変わっていくので保存せず、必要なときに検索し直す。</summary>
        [NonSerialized] private MaterialPropertyRepair.ScanResult _materialScan;

        private readonly HashSet<string> _expandedGuids = new HashSet<string>();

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

            DrawCheck();
            EditorGUILayout.Space(12f);
            DrawBuildCheckSettings();
            EditorGUILayout.Space(12f);
            DrawMaterialRepair();
        }

        // ------------------------------------------------------------------
        // チェック
        // ------------------------------------------------------------------

        private static void DrawCheck()
        {
            EditorGUILayout.LabelField("Missing 参照のチェック", EditorStyles.boldLabel);
            EditorGUILayout.LabelField(
                "存在しないアセットへの参照と UnityEvent の関数参照切れを探し、結果を Console に出力します。",
                EditorStyles.wordWrappedMiniLabel);

            using (new EditorGUILayout.HorizontalScope())
            {
                DrawCheckButton(
                    "開いているシーンをチェック",
                    "現在開いているシーンと、それらが依存する Prefab / マテリアルを検査します。",
                    MissingReferenceBuildCheck.CheckScope.OpenScenes);
                DrawCheckButton(
                    MissingReferenceBuildCheck.ProjectCheckButtonLabel,
                    "Assets 配下 (と編集できるパッケージ内) の全シーン・全 Prefab・全マテリアルと、それらが依存する Prefab / マテリアルを検査します。\n" +
                    "ビルド時のチェックの対象も含まれます。",
                    MissingReferenceBuildCheck.CheckScope.Project);
            }

            DrawSetting(
                "リモートパッケージ内の Missing を無視する",
                "レジストリ / Git / tarball から取得した、プロジェクト側で編集できないパッケージ (Library/PackageCache) 内のアセットが持つ Missing を報告しません。" +
                "プロジェクト側のアセットからパッケージ内のアセットへの参照切れは、引き続き報告します。\n" +
                "ビルド時のチェックにも適用されます。",
                PackageAssetUtility.IgnoreRemotePackages,
                value => PackageAssetUtility.IgnoreRemotePackages = value);
        }

        private static void DrawCheckButton(string label, string tooltip, MissingReferenceBuildCheck.CheckScope scope)
        {
            if (GUILayout.Button(new GUIContent(label, tooltip), GUILayout.Height(CheckButtonHeight)))
            {
                // 保存確認ダイアログや進捗バーを OnGUI の途中で出すとレイアウトが崩れるため、描画の後に実行する
                EditorApplication.delayCall += () => MissingReferenceBuildCheck.RunManually(scope);
            }
        }

        // ------------------------------------------------------------------
        // ビルド時のチェック
        // ------------------------------------------------------------------

        private static void DrawBuildCheckSettings()
        {
            EditorGUILayout.LabelField("ビルド時のチェック", EditorStyles.boldLabel);

            DrawSetting(
                "ビルド開始時にチェックし、Missing があればビルドを中止する",
                "Build Settings の有効なシーンと、それらが依存する Prefab / マテリアルを、ビルド開始前に検査します。",
                MissingReferenceBuildCheck.Enabled,
                value => MissingReferenceBuildCheck.Enabled = value);

            using (new EditorGUI.IndentLevelScope())
            using (new EditorGUI.DisabledScope(!MissingReferenceBuildCheck.Enabled))
            {
                DrawSetting(
                    "Resources フォルダのアセットも対象にする",
                    "Resources フォルダ内のアセット (Editor フォルダ配下を除く) とその依存も検査します。",
                    BuildCheckTargets.IncludeResources,
                    value => BuildCheckTargets.IncludeResources = value);

                using (new EditorGUI.DisabledScope(!BuildCheckTargets.AddressablesAvailable))
                {
                    DrawSetting(
                        BuildCheckTargets.AddressablesAvailable
                            ? "Addressables のグループも対象にする"
                            : "Addressables のグループも対象にする (パッケージ未導入)",
                        "Include In Build が有効な Addressables グループのアセットとその依存も検査します。",
                        BuildCheckTargets.IncludeAddressables,
                        value => BuildCheckTargets.IncludeAddressables = value);
                }
            }
        }

        /// <summary>EditorPrefs に保存する設定のトグル。描画のたびに書き込まないよう、変更があったときだけ保存する。</summary>
        private static void DrawSetting(string label, string tooltip, bool value, Action<bool> save)
        {
            var newValue = EditorGUILayout.ToggleLeft(new GUIContent(label, tooltip), value);
            if (newValue != value)
            {
                save(newValue);
            }
        }

        // ------------------------------------------------------------------
        // マテリアルのテクスチャ参照切れ
        // ------------------------------------------------------------------

        private void DrawMaterialRepair()
        {
            EditorGUILayout.LabelField(MissingReferenceBuildCheck.MaterialRepairSectionLabel, EditorStyles.boldLabel);
            EditorGUILayout.LabelField(
                "存在しないテクスチャを参照しているマテリアルを探し、テクスチャごとにまとめて置き換えます。" +
                "git で管理されているプロジェクトでは、履歴から GUID が変わった後のテクスチャを候補として提示します。",
                EditorStyles.wordWrappedMiniLabel);

            if (GUILayout.Button(
                    new GUIContent(
                        "参照切れのテクスチャを検索",
                        "Assets 配下と編集できるパッケージ内の全マテリアル (.mat) が対象です。")))
            {
                EditorApplication.delayCall += () =>
                {
                    _materialScan = MaterialPropertyRepair.Find();
                    Repaint();
                };
            }

            if (_materialScan == null)
            {
                return;
            }

            var textures = _materialScan.Textures;
            if (textures.Count == 0)
            {
                EditorGUILayout.HelpBox("テクスチャの参照切れはありません。", MessageType.Info);
                return;
            }

            if (!_materialScan.GitAvailable)
            {
                EditorGUILayout.HelpBox(
                    "git の履歴を利用できないため、置き換えの候補は探していません。置き換え先を手動で指定してください。",
                    MessageType.None);
            }

            var replaceable = new List<MaterialPropertyRepair.LostTexture>();
            var hiddenOnly = new List<MaterialPropertyRepair.LostTexture>();
            foreach (var lost in textures)
            {
                DrawLostTexture(lost);
                if (lost.Replacement != null)
                {
                    replaceable.Add(lost);
                }
                else if (lost.IsHiddenOnly)
                {
                    hiddenOnly.Add(lost);
                }
            }

            EditorGUILayout.Space();
            using (new EditorGUI.DisabledScope(replaceable.Count == 0))
            {
                if (GUILayout.Button($"置き換え先が入っている {replaceable.Count} 件を全て置き換え"))
                {
                    EditorApplication.delayCall += () => ApplyAll(
                        replaceable,
                        $"{replaceable.Count} 個のテクスチャの参照切れを、それぞれの置き換え先に置き換えます。");
                }
            }

            if (hiddenOnly.Count > 0 &&
                GUILayout.Button(
                    new GUIContent(
                        $"Inspector に表示されない {hiddenOnly.Count} 件を全て None にする",
                        "Inspector に表示されないプロパティ (HideInInspector か、現在のシェーダーが使わないプロパティ) だけが参照していて、" +
                        "置き換え先が入っていないものを None にします。")))
            {
                EditorApplication.delayCall += () => ApplyAll(
                    hiddenOnly,
                    $"Inspector に表示されないプロパティだけが参照している {hiddenOnly.Count} 個のテクスチャの参照切れを None にします。");
            }
        }

        private void DrawLostTexture(MaterialPropertyRepair.LostTexture lost)
        {
            using var box = new EditorGUILayout.VerticalScope(EditorStyles.helpBox);

            var title = lost.FormerPath != null ? Path.GetFileName(lost.FormerPath) : $"GUID {lost.Guid}";
            var wasExpanded = _expandedGuids.Contains(lost.Guid);
            var isExpanded = EditorGUILayout.Foldout(
                wasExpanded,
                new GUIContent(
                    $"{title} ({lost.Usages.Count} マテリアル)",
                    $"以前のパス: {lost.FormerPath ?? "不明"}\nGUID: {lost.Guid}"),
                true);
            if (isExpanded != wasExpanded)
            {
                if (isExpanded)
                {
                    _expandedGuids.Add(lost.Guid);
                }
                else
                {
                    _expandedGuids.Remove(lost.Guid);
                }
            }

            if (isExpanded)
            {
                using (new EditorGUI.IndentLevelScope())
                {
                    if (lost.FormerPath != null)
                    {
                        EditorGUILayout.LabelField("以前のパス: " + lost.FormerPath, EditorStyles.wordWrappedMiniLabel);
                    }

                    foreach (var usage in lost.Usages)
                    {
                        DrawUsage(usage);
                    }
                }
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                // 高さを 1 行に固定しないと、テクスチャ用の大きなサムネイル表示になる
                lost.Replacement = (Texture)EditorGUILayout.ObjectField(
                    lost.Replacement,
                    typeof(Texture),
                    false,
                    GUILayout.Height(EditorGUIUtility.singleLineHeight));

                using (new EditorGUI.DisabledScope(lost.Replacement == null))
                {
                    if (GUILayout.Button(
                            new GUIContent("置き換え", "このテクスチャを参照している全マテリアルを、左の欄のテクスチャに置き換えます。"),
                            GUILayout.Width(RowButtonWidth)))
                    {
                        var replacement = lost.Replacement;
                        EditorApplication.delayCall += () => Apply(lost, replacement);
                    }
                }

                if (GUILayout.Button(
                        new GUIContent("None にする", "このテクスチャを参照している全マテリアルの参照を None にします。"),
                        GUILayout.Width(RowButtonWidth)))
                {
                    EditorApplication.delayCall += () => Apply(lost, null);
                }
            }

            var note = lost.CandidateNote;
            if (lost.IsHiddenOnly)
            {
                const string hiddenNote = "Inspector に表示されないプロパティだけが参照しています";
                note = string.IsNullOrEmpty(note) ? hiddenNote : $"{note} / {hiddenNote}";
            }

            if (!string.IsNullOrEmpty(note))
            {
                EditorGUILayout.LabelField(note, EditorStyles.wordWrappedMiniLabel);
            }
        }

        private static void DrawUsage(MaterialPropertyRepair.Usage usage)
        {
            var rect = EditorGUI.IndentedRect(EditorGUILayout.GetControlRect());
            var content = new GUIContent(
                $"{Path.GetFileNameWithoutExtension(usage.Path)} : {string.Join(", ", usage.PropertyLabels)}",
                usage.Path);
            if (GUI.Button(rect, content, EditorStyles.linkLabel))
            {
                EditorGUIUtility.PingObject(usage.Material);
            }
        }

        private void Apply(MaterialPropertyRepair.LostTexture lost, Texture replacement)
        {
            MaterialPropertyRepair.Replace(lost, replacement);
            _materialScan?.Textures.Remove(lost);
            Repaint();
        }

        private void ApplyAll(List<MaterialPropertyRepair.LostTexture> targets, string message)
        {
            if (!EditorUtility.DisplayDialog(MissingReferenceBuildCheck.MaterialRepairSectionLabel, message, "実行", "キャンセル"))
            {
                return;
            }

            foreach (var lost in targets)
            {
                MaterialPropertyRepair.Replace(lost, lost.Replacement);
                _materialScan?.Textures.Remove(lost);
            }

            Repaint();
        }
    }
}
