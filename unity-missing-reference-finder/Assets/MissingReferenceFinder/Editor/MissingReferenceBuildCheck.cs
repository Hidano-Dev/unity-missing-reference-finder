using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Hidano.MissingReferenceFinder.Editor
{
    /// <summary>
    /// ビルド開始前に Build Settings に登録された各シーンファイル (.unity)・Resources フォルダ内のアセット・
    /// Addressables のグループのアセット (<see cref="BuildCheckTargets"/>) と、
    /// それらが依存するシーン・Prefab ファイル (.prefab)・マテリアルファイル (.mat) を直接読み、
    /// 参照先アセットの GUID が AssetDatabase に存在しないもの (= Missing) と、
    /// UnityEvent の呼び出し先の関数が存在しないもの (= Missing Function) を検出してビルドを中止する。
    ///
    /// ビルド中に読み込まれるシーンでは Missing 参照が解決済みになっており instanceID ベースの判定が効かないため、
    /// メモリ上のオブジェクトではなくファイル上の GUID を検査する。
    ///
    /// ログには「どのファイルの / どの GameObject (階層パス) の / 上から何番目のどのコンポーネントの / どのフィールド」が
    /// 壊れているかと、その対処法を出力する。Prefab インスタンス内のオブジェクトは元 Prefab を読み込んで名前を解決する。
    ///
    /// 有効/無効はメニュー (Tools/Hidano/MissingReferenceFinder/Check Missing References On Build) または
    /// <see cref="MissingReferenceFinderWindow"/> から切り替えられる。
    ///
    /// 同じ検査を、開いているシーンやプロジェクト全体を対象に手動で実行する場合は <see cref="RunManually"/> を使う
    /// (ウィンドウのボタンとメニューもこれを呼ぶ)。
    /// </summary>
    public sealed class MissingReferenceBuildCheck : IPreprocessBuildWithReport
    {
        private const string EditorPrefsKey = "Hidano.MissingReferenceBuildCheck.Enabled";
        private const string LogPrefix = "[MissingReferenceBuildCheck]";
        private const string ProgressTitle = "Missing Reference Build Check";

        /// <summary>ログの「使用元」に並べる最大数。プロジェクト全体の検査では共有マテリアルの使用元が数百になるため。</summary>
        private const int MaxUsedByLabels = 8;

        /// <summary>ログの対処法で案内する、<see cref="MissingReferenceFinderWindow"/> のマテリアル修復の見出し。</summary>
        internal const string MaterialRepairSectionLabel = "マテリアルのテクスチャ参照切れ";

        /// <summary>ログの対処法で案内する、<see cref="MissingReferenceFinderWindow"/> のプロジェクト全体チェックのボタンの表示名。</summary>
        internal const string ProjectCheckButtonLabel = "プロジェクト全体をチェック";

        /// <summary>階層パス解決時の無限ループ防止用。</summary>
        private const int MaxPathDepth = 64;

        // 例: "--- !u!114 &123456789" / "--- !u!1 &123 stripped"
        private static readonly Regex DocumentHeaderRegex =
            new Regex(@"^--- !u!(\d+) &(-?\d+)", RegexOptions.Compiled);

        // 例: "  prefab: {fileID: 123, guid: 0123456789abcdef0123456789abcdef, type: 3}"
        private static readonly Regex GuidRegex =
            new Regex(@"guid:\s*([0-9a-fA-F]{32})", RegexOptions.Compiled);

        // 例: "  m_GameObject: {fileID: 123456}"
        private static readonly Regex GameObjectRefRegex =
            new Regex(@"^\s*m_GameObject:\s*\{fileID:\s*(-?\d+)\}", RegexOptions.Compiled);

        // 例: "  m_CorrespondingSourceObject: {fileID: 123, guid: ..., type: 3}"
        private static readonly Regex CorrespondingSourceRegex =
            new Regex(@"^\s*m_CorrespondingSourceObject:\s*\{fileID:\s*(-?\d+)", RegexOptions.Compiled);

        // 例: "  m_PrefabInstance: {fileID: 123}"
        private static readonly Regex PrefabInstanceRefRegex =
            new Regex(@"^\s*m_PrefabInstance:\s*\{fileID:\s*(-?\d+)\}", RegexOptions.Compiled);

        // Transform / RectTransform の親 Transform。例: "  m_Father: {fileID: 123}"
        private static readonly Regex FatherRegex =
            new Regex(@"^\s*m_Father:\s*\{fileID:\s*(-?\d+)\}", RegexOptions.Compiled);

        // GameObject が持つコンポーネント一覧。例: "  - component: {fileID: 123}"
        private static readonly Regex ComponentListItemRegex =
            new Regex(@"^\s*-\s*component:\s*\{fileID:\s*(-?\d+)\}", RegexOptions.Compiled);

        // MonoBehaviour のスクリプト。例: "  m_Script: {fileID: 11500000, guid: ..., type: 3}"
        private static readonly Regex ScriptRegex =
            new Regex(@"^\s*m_Script:\s*\{fileID:\s*-?\d+,\s*guid:\s*([0-9a-fA-F]{32})", RegexOptions.Compiled);

        // PrefabInstance の元 Prefab。例: "  m_SourcePrefab: {fileID: 100100000, guid: ..., type: 3}"
        private static readonly Regex SourcePrefabRegex =
            new Regex(@"^\s*m_SourcePrefab:\s*\{fileID:\s*-?\d+,\s*guid:\s*([0-9a-fA-F]{32})", RegexOptions.Compiled);

        // PrefabInstance の親 Transform。例: "    m_TransformParent: {fileID: 123}"
        private static readonly Regex TransformParentRegex =
            new Regex(@"^\s*m_TransformParent:\s*\{fileID:\s*(-?\d+)\}", RegexOptions.Compiled);

        // PrefabInstance の m_Modifications 各要素。例: "    - target: {fileID: 123, guid: ..., type: 3}"
        private static readonly Regex ModificationTargetRegex =
            new Regex(@"^\s*-\s*target:\s*\{fileID:\s*(-?\d+)", RegexOptions.Compiled);

        private static readonly Regex ModificationPropertyPathRegex =
            new Regex(@"^\s*propertyPath:\s*(.*)$", RegexOptions.Compiled);

        private static readonly Regex ModificationValueRegex =
            new Regex(@"^\s*value:\s*(.*)$", RegexOptions.Compiled);

        // 例: "      objectReference: {fileID: 123, guid: ..., type: 3}"
        private static readonly Regex ModificationObjectReferenceRegex =
            new Regex(@"^\s*objectReference:\s*\{fileID:\s*(-?\d+)(?:,\s*guid:\s*([0-9a-fA-F]{32}))?", RegexOptions.Compiled);

        // 行の値部分。例: "      - m_Target: {fileID: 123}" → "{fileID: 123}"
        private static readonly Regex LineValueRegex =
            new Regex(@"^\s*(?:-\s+)?[A-Za-z_][A-Za-z0-9_]*:\s?(.*)$", RegexOptions.Compiled);

        // 例: "{fileID: 123, guid: ..., type: 3}"
        private static readonly Regex ObjectReferenceValueRegex =
            new Regex(@"\{fileID:\s*(-?\d+)(?:,\s*guid:\s*([0-9a-fA-F]{32}))?", RegexOptions.Compiled);

        // UnityEvent の呼び出しのフィールド (YamlPathTracker のパス表記)。例: "m_OnClick.m_PersistentCalls.m_Calls[0].m_MethodName"
        private static readonly Regex PersistentCallPathRegex =
            new Regex(@"^(.+)\.m_PersistentCalls\.m_Calls\[(\d+)\]\.(" + PersistentCallFieldPattern + ")$", RegexOptions.Compiled);

        // PrefabInstance のオーバーライドの propertyPath。例: "m_OnClick.m_PersistentCalls.m_Calls.Array.data[0].m_MethodName"
        private static readonly Regex PersistentCallOverridePathRegex =
            new Regex(@"^(.+)\.m_PersistentCalls\.m_Calls\.Array\.data\[(\d+)\]\.(" + PersistentCallFieldPattern + ")$", RegexOptions.Compiled);

        private const string PersistentCallFieldPattern =
            @"m_Target|m_TargetAssemblyTypeName|m_MethodName|m_Mode|m_Arguments\.m_ObjectArgumentAssemblyTypeName";

        // マテリアルのテクスチャ (YamlPathTracker のパス表記)。
        // 新形式: "m_SavedProperties.m_TexEnvs[0]._BaseMap.m_Texture" / 旧形式: "m_SavedProperties.m_TexEnvs[0].second.m_Texture"
        private static readonly Regex MaterialTexturePathRegex =
            new Regex(@"^m_SavedProperties\.m_TexEnvs\[\d+\]\.([^.]+)\.m_Texture$", RegexOptions.Compiled);

        // 旧形式のプロパティ名。例: "m_SavedProperties.m_TexEnvs[0].first.name"
        private static readonly Regex MaterialTextureLegacyNamePathRegex =
            new Regex(@"^m_SavedProperties\.m_TexEnvs\[\d+\]\.first\.name$", RegexOptions.Compiled);

        // PrefabInstance の m_RemovedComponents / m_RemovedGameObjects 各要素。例: "    - {fileID: 123, guid: ..., type: 3}"
        private static readonly Regex RemovedObjectItemRegex =
            new Regex(@"^\s*-\s*\{fileID:\s*(-?\d+)", RegexOptions.Compiled);

        private const string RemovedComponentsKey = "m_RemovedComponents";
        private const string RemovedGameObjectsKey = "m_RemovedGameObjects";

        // 例: "  m_Name: Foo"
        private static readonly Regex NameRegex =
            new Regex(@"^\s*m_Name:\s*(.*)$", RegexOptions.Compiled);

        // ドキュメント直下 (インデント 2) のキー。MonoBehaviour のフィールド名列挙に使う
        private static readonly Regex TopLevelKeyRegex =
            new Regex(@"^  ([A-Za-z_][A-Za-z0-9_]*):", RegexOptions.Compiled);

        /// <summary>
        /// Unity YAML の行をインデントに基づいて追跡し、現在行の完全パス ("_entries[1]._material") と末尾キーを返す。
        /// Unity は list 要素を親キーと同じインデントの "- " で書き、要素の中身はその 2 桁右に置く。
        /// </summary>
        private sealed class YamlPathTracker
        {
            private sealed class Frame
            {
                public int Indent;
                public string Key;
                public int Index = -1;
            }

            // 例: "    - target: {...}" → indent=4, item="- ", rest="target: {...}"
            private static readonly Regex LineRegex =
                new Regex(@"^( *)(- +)?(.*)$", RegexOptions.Compiled);

            private static readonly Regex RestKeyRegex =
                new Regex(@"^([A-Za-z_][A-Za-z0-9_]*):", RegexOptions.Compiled);

            private readonly List<Frame> _frames = new List<Frame>();

            public string Path { get; private set; } = "?";
            public string LeafKey { get; private set; } = "?";

            public void Reset()
            {
                _frames.Clear();
                Path = "?";
                LeafKey = "?";
            }

            public void Feed(string line)
            {
                var match = LineRegex.Match(line);
                var indent = match.Groups[1].Length;
                var isListItem = match.Groups[2].Success;
                var rest = match.Groups[3].Value;

                // より深い階層から戻ってきたので、子フレームを捨てる
                PopWhile(frame => frame.Indent > indent);

                if (isListItem)
                {
                    if (_frames.Count > 0 && _frames[_frames.Count - 1].Indent == indent)
                    {
                        _frames[_frames.Count - 1].Index++;
                    }

                    indent += match.Groups[2].Length;
                }

                var keyMatch = RestKeyRegex.Match(rest);
                if (keyMatch.Success)
                {
                    PopWhile(frame => frame.Indent >= indent);

                    // インデント 0 は "MonoBehaviour:" のようなクラス名行なのでパスには含めない
                    if (indent > 0)
                    {
                        _frames.Add(new Frame { Indent = indent, Key = keyMatch.Groups[1].Value });
                    }
                }

                var builder = new StringBuilder();
                foreach (var frame in _frames)
                {
                    if (builder.Length > 0)
                    {
                        builder.Append('.');
                    }

                    builder.Append(frame.Key);
                    if (frame.Index >= 0)
                    {
                        builder.Append('[').Append(frame.Index).Append(']');
                    }
                }

                Path = builder.Length > 0 ? builder.ToString() : "?";
                LeafKey = _frames.Count > 0 ? _frames[_frames.Count - 1].Key : "?";
            }

            private void PopWhile(Func<Frame, bool> predicate)
            {
                while (_frames.Count > 0 && predicate(_frames[_frames.Count - 1]))
                {
                    _frames.RemoveAt(_frames.Count - 1);
                }
            }
        }

        /// <summary>Unity 組み込みリソースや null を表す GUID。AssetDatabase 上に存在しないので除外する。</summary>
        private static readonly HashSet<string> BuiltinGuids = new HashSet<string>
        {
            "0000000000000000f000000000000000", // Resources/unity_builtin_extra
            "0000000000000000e000000000000000", // Library/unity default resources
            "00000000000000000000000000000000", // null (m_SceneGUID など)
        };

        /// <summary>
        /// Prefab インスタンス由来の内部参照。元 Prefab が消えている場合は PrefabInstance 側で 1 件にまとめて報告するので除外する。
        /// </summary>
        private static readonly HashSet<string> IgnoredKeys = new HashSet<string>
        {
            "m_CorrespondingSourceObject",
        };

        /// <summary>MonoBehaviour が標準で持つキー。Missing Script の手掛かりとしてフィールド名を列挙する際に除外する。</summary>
        private static readonly HashSet<string> StandardMonoBehaviourKeys = new HashSet<string>
        {
            "m_ObjectHideFlags",
            "m_CorrespondingSourceObject",
            "m_PrefabInstance",
            "m_PrefabAsset",
            "m_GameObject",
            "m_Enabled",
            "m_EditorHideFlags",
            "m_Script",
            "m_Name",
            "m_EditorClassIdentifier",
            "serializedVersion",
        };

        /// <summary>組み込みコンポーネントの ClassID → 型名。実オブジェクトを解決できない場合の表示用。</summary>
        private static readonly Dictionary<int, string> BuiltinClassNames = new Dictionary<int, string>
        {
            { 1, "GameObject" }, { 4, "Transform" }, { 20, "Camera" }, { 21, "Material" }, { 23, "MeshRenderer" },
            { 33, "MeshFilter" }, { 54, "Rigidbody" }, { 64, "MeshCollider" }, { 65, "BoxCollider" },
            { 81, "AudioListener" }, { 82, "AudioSource" }, { 95, "Animator" }, { 96, "TrailRenderer" },
            { 108, "Light" }, { 111, "Animation" }, { 114, "MonoBehaviour" }, { 120, "LineRenderer" },
            { 135, "SphereCollider" }, { 136, "CapsuleCollider" }, { 137, "SkinnedMeshRenderer" },
            { 198, "ParticleSystem" }, { 199, "ParticleSystemRenderer" }, { 212, "SpriteRenderer" },
            { 215, "ReflectionProbe" }, { 218, "Terrain" }, { 220, "LightProbeGroup" }, { 222, "CanvasRenderer" },
            { 223, "Canvas" }, { 224, "RectTransform" }, { 225, "CanvasGroup" }, { 328, "VideoPlayer" },
            { 1001, "PrefabInstance" },
        };

        private const int GameObjectClassId = 1;
        private const int TransformClassId = 4;
        private const int MaterialClassId = 21;
        private const int MonoBehaviourClassId = 114;
        private const int RectTransformClassId = 224;
        private const int PrefabInstanceClassId = 1001;

        private const string SourcePrefabKey = "m_SourcePrefab";
        private const string ScriptKey = "m_Script";

        public static bool Enabled
        {
            get => EditorPrefs.GetBool(EditorPrefsKey, true);
            set => EditorPrefs.SetBool(EditorPrefsKey, value);
        }

        public int callbackOrder => -100;

        [MenuItem(MenuPaths.BuildCheckToggle, false, MenuPaths.BuildCheckTogglePriority)]
        private static void ToggleEnabled()
        {
            Enabled = !Enabled;
        }

        [MenuItem(MenuPaths.BuildCheckToggle, true, MenuPaths.BuildCheckTogglePriority)]
        private static bool ToggleEnabledValidate()
        {
            Menu.SetChecked(MenuPaths.BuildCheckToggle, Enabled);
            return true;
        }

        /// <summary>検査の対象範囲。</summary>
        public enum CheckScope
        {
            /// <summary>ビルド時の対象 (Build Settings のシーン・Resources・Addressables と、それらの依存)。</summary>
            BuildTargets,

            /// <summary>現在開いているシーンと、それらの依存。</summary>
            OpenScenes,

            /// <summary>ビルド対象かどうかに関係なく、プロジェクト内の全シーン・全 Prefab・全マテリアルと、それらの依存。</summary>
            Project,
        }

        [MenuItem(MenuPaths.ProjectCheckRun, false, MenuPaths.ProjectCheckRunPriority)]
        private static void RunProjectCheckFromMenu()
        {
            RunManually(CheckScope.Project);
        }

        /// <summary>
        /// ビルドせずに、ビルド時と同じ判定の検査を実行して Missing の件数を返す。
        /// ファイルを直接読むので、未保存のシーン・アセットは先に保存する (シーンは確認ダイアログを出す)。
        /// 保存の確認でキャンセルされた場合は検査せずに -1 を返す。
        /// </summary>
        public static int RunManually(CheckScope scope)
        {
            if (!SaveUnsavedChanges())
            {
                Debug.Log($"{LogPrefix} シーンの保存がキャンセルされたため、チェックを中止しました。");
                return -1;
            }

            var missingCount = Check(scope, out _);
            if (missingCount == 0)
            {
                Debug.Log($"{LogPrefix} Missing 参照はありませんでした。");
            }

            return missingCount;
        }

        /// <summary>
        /// メモリ上の未保存の変更をファイルに書き出す。Inspector で直した直後のマテリアルや Prefab は、
        /// 保存するまでファイルに古い参照が残っているため。シーンの保存をキャンセルされた場合は false。
        /// </summary>
        private static bool SaveUnsavedChanges()
        {
            if (!EditorApplication.isPlayingOrWillChangePlaymode &&
                !EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
            {
                return false;
            }

            AssetDatabase.SaveAssets();
            return true;
        }

        public void OnPreprocessBuild(BuildReport report)
        {
            if (!Enabled)
            {
                return;
            }

            // 手動チェックと同じく、保存済みの内容を検査する
            AssetDatabase.SaveAssets();

            var missingCount = Check(CheckScope.BuildTargets, out var breakdown);
            if (missingCount > 0)
            {
                throw new BuildFailedException(
                    $"{LogPrefix} ビルド対象 (シーン・Resources・Addressables とその依存 Prefab / マテリアル) に Missing 参照が {missingCount} 件あるためビルドを中止しました。\n" +
                    $"内訳: {breakdown}\n" +
                    "Console で \"[Missing\" を検索し、各エラーログを選択すると「GameObject / コンポーネント / フィールド / 対処」の詳細が表示されます。" +
                    "ログをクリックすると該当オブジェクトが選択されます (シーンを開いている場合)。\n" +
                    $"修正後は {MenuPaths.OpenWindow} のウィンドウにある「{ProjectCheckButtonLabel}」でビルドせずに再確認できます。");
            }
        }

        /// <summary>ファイル検査の対象。シーンと、それ以外 (Prefab / マテリアル) に分けて登録順に持つ。</summary>
        private sealed class TargetSet
        {
            public readonly List<string> ScenePaths = new List<string>();
            public readonly List<string> DependencyPaths = new List<string>();

            /// <summary>サマリーログに出す起点の説明 (例: "Build Settings 3 シーン")。</summary>
            public readonly List<string> Summary = new List<string>();

            /// <summary>設定により検査から外したリモートパッケージ内のファイル。</summary>
            public readonly HashSet<string> IgnoredRemotePaths = new HashSet<string>();

            private readonly Dictionary<string, List<string>> _usedBy = new Dictionary<string, List<string>>();
            private readonly bool _ignoreRemotePackages = PackageAssetUtility.IgnoreRemotePackages;

            public int Count => ScenePaths.Count + DependencyPaths.Count;

            public List<string> GetUsedBy(string path)
            {
                return _usedBy[path];
            }

            /// <summary>対象を使用元ラベル付きで登録する (起点そのものはラベルなし)。検査しない種類のファイルは無視する。</summary>
            public void Add(string path, string usedByLabel)
            {
                var isScene = path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase);
                if (!isScene && !IsCheckedDependency(path))
                {
                    return;
                }

                if (!_usedBy.TryGetValue(path, out var usedBy))
                {
                    if (_ignoreRemotePackages && PackageAssetUtility.IsInRemotePackage(path))
                    {
                        IgnoredRemotePaths.Add(path);
                        return;
                    }

                    if (!File.Exists(path))
                    {
                        return;
                    }

                    usedBy = new List<string>();
                    _usedBy.Add(path, usedBy);
                    (isScene ? ScenePaths : DependencyPaths).Add(path);
                }

                if (usedByLabel != null && !usedBy.Contains(usedByLabel))
                {
                    usedBy.Add(usedByLabel);
                }
            }
        }

        /// <summary>
        /// <paramref name="scope"/> の起点と、それらが依存するシーン / Prefab / マテリアルを全て検査し、Missing の総数を返す。
        /// </summary>
        private static int Check(CheckScope scope, out string breakdown)
        {
            var total = 0;
            var warnings = new WarningCounts();
            var fileCounts = new List<(string Path, int Count)>();
            var targets = new TargetSet();

            PackageAssetUtility.ClearCache();
            PrefabAssetCache.Clear();
            try
            {
                switch (scope)
                {
                    case CheckScope.OpenScenes:
                        CollectOpenSceneTargets(targets);
                        break;
                    case CheckScope.Project:
                        CollectProjectTargets(targets);
                        break;
                    default:
                        CollectBuildTargets(targets);
                        break;
                }

                var index = 0;
                foreach (var scenePath in targets.ScenePaths)
                {
                    EditorUtility.DisplayProgressBar(ProgressTitle, scenePath, (float)index++ / targets.Count);
                    var count = CheckYamlFile(scenePath, true, targets.GetUsedBy(scenePath), ref warnings);
                    if (count > 0)
                    {
                        fileCounts.Add((scenePath, count));
                    }

                    total += count;
                }

                foreach (var dependencyPath in targets.DependencyPaths)
                {
                    EditorUtility.DisplayProgressBar(ProgressTitle, dependencyPath, (float)index++ / targets.Count);
                    var count = CheckYamlFile(dependencyPath, false, targets.GetUsedBy(dependencyPath), ref warnings);
                    if (count > 0)
                    {
                        fileCounts.Add((dependencyPath, count));
                    }

                    total += count;
                }
            }
            finally
            {
                EditorUtility.ClearProgressBar();
                PrefabAssetCache.Clear();
            }

            var breakdownBuilder = new StringBuilder();
            foreach (var (path, count) in fileCounts)
            {
                if (breakdownBuilder.Length > 0)
                {
                    breakdownBuilder.Append(", ");
                }

                breakdownBuilder.Append(Path.GetFileName(path)).Append(": ").Append(count).Append(" 件");
            }

            breakdown = breakdownBuilder.Length > 0 ? breakdownBuilder.ToString() : "なし";

            var prefabCount = targets.DependencyPaths.FindAll(path => path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)).Count;
            var materialCount = targets.DependencyPaths.Count - prefabCount;
            var summary = $"{LogPrefix} 検査完了: {targets.ScenePaths.Count} シーン / {prefabCount} Prefab / {materialCount} マテリアル / Missing {total} 件" +
                          $" (起点: {string.Join(" / ", targets.Summary)})";
            if (warnings.UnusedOverride > 0)
            {
                summary += $" / 未使用オーバーライド {warnings.UnusedOverride} 件 (警告のみ・ビルドは継続)";
            }

            if (warnings.UnusedMaterialProperty > 0)
            {
                summary += $" / 未使用マテリアルプロパティ {warnings.UnusedMaterialProperty} 件 (警告のみ・ビルドは継続)";
            }

            if (targets.IgnoredRemotePaths.Count > 0)
            {
                summary += $" / リモートパッケージ内の {targets.IgnoredRemotePaths.Count} ファイルは検査対象外 (設定で無視)";
            }

            if (total > 0)
            {
                summary += $"\n内訳: {breakdown}";
            }

            Debug.Log(summary);
            return total;
        }

        /// <summary>
        /// ビルド時の対象: Build Settings の有効なシーン・Resources フォルダ内のアセット・Addressables のグループのアセットと、それらの依存。
        /// </summary>
        private static void CollectBuildTargets(TargetSet targets)
        {
            var buildSceneCount = 0;
            foreach (var buildScene in EditorBuildSettings.scenes)
            {
                if (!buildScene.enabled)
                {
                    continue;
                }

                if (string.IsNullOrEmpty(buildScene.path) || !File.Exists(buildScene.path))
                {
                    Debug.LogWarning($"{LogPrefix} Build Settings に登録されたシーンが見つかりません: {buildScene.path}");
                    continue;
                }

                buildSceneCount++;
                targets.Add(buildScene.path, null);

                var sceneName = Path.GetFileNameWithoutExtension(buildScene.path);
                foreach (var dependency in AssetDatabase.GetDependencies(buildScene.path, true))
                {
                    if (dependency != buildScene.path)
                    {
                        targets.Add(dependency, sceneName);
                    }
                }
            }

            targets.Summary.Add($"Build Settings {buildSceneCount} シーン");

            var sources = new List<BuildCheckTargets.Source>();
            if (BuildCheckTargets.IncludeResources)
            {
                var resources = BuildCheckTargets.CollectResources();
                sources.Add(resources);
                targets.Summary.Add($"Resources {resources.Roots.Count} アセット");
            }

            if (BuildCheckTargets.IncludeAddressables && BuildCheckTargets.AddressablesAvailable)
            {
                var addressables = BuildCheckTargets.CollectAddressables();
                sources.AddRange(addressables);
                var entryCount = 0;
                foreach (var source in addressables)
                {
                    entryCount += source.Roots.Count;
                }

                targets.Summary.Add($"Addressables {addressables.Count} グループ {entryCount} アセット");
            }

            foreach (var source in sources)
            {
                // GetDependencies は起点自身も返す
                foreach (var dependency in AssetDatabase.GetDependencies(source.Roots.ToArray(), true))
                {
                    targets.Add(dependency, source.Label);
                }
            }
        }

        /// <summary>開いているシーンの対象: 現在ロードされている保存済みのシーンと、それらの依存。</summary>
        private static void CollectOpenSceneTargets(TargetSet targets)
        {
            var sceneCount = 0;
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (!scene.isLoaded)
                {
                    continue;
                }

                if (string.IsNullOrEmpty(scene.path) || !File.Exists(scene.path))
                {
                    var sceneLabel = string.IsNullOrEmpty(scene.name) ? "Untitled" : scene.name;
                    Debug.LogWarning($"{LogPrefix} 一度も保存されていないシーン ({sceneLabel}) はファイルが無いため検査できません。保存してから実行してください。");
                    continue;
                }

                sceneCount++;
                targets.Add(scene.path, null);
                foreach (var dependency in AssetDatabase.GetDependencies(scene.path, true))
                {
                    if (dependency != scene.path)
                    {
                        targets.Add(dependency, scene.name);
                    }
                }
            }

            targets.Summary.Add($"開いている {sceneCount} シーン");
        }

        /// <summary>
        /// プロジェクト全体の対象: Assets 配下と編集できるパッケージ (Embedded / Local) 内の全シーン・全 Prefab・全マテリアルと、それらの依存。
        /// ビルド時の対象は基本的にこの中に含まれるので、ここでエラーが 0 件ならビルド時のチェックも通る。
        /// リモートパッケージ内のファイルは使われていないものが大半なので起点にはせず、依存として辿り着いたものだけ検査する。
        /// </summary>
        private static void CollectProjectTargets(TargetSet targets)
        {
            var roots = new List<string>();
            foreach (var path in AssetDatabase.GetAllAssetPaths())
            {
                var isScene = path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase);
                if (!isScene && !IsCheckedDependency(path))
                {
                    continue;
                }

                var isInAssets = path.StartsWith("Assets/", StringComparison.Ordinal);
                var isInEditablePackage = path.StartsWith("Packages/", StringComparison.Ordinal) &&
                                          !PackageAssetUtility.IsInRemotePackage(path);
                if (isInAssets || isInEditablePackage)
                {
                    roots.Add(path);
                }
            }

            roots.Sort(StringComparer.Ordinal);

            var sceneCount = 0;
            var prefabCount = 0;
            for (var i = 0; i < roots.Count; i++)
            {
                var root = roots[i];
                EditorUtility.DisplayProgressBar(ProgressTitle, "対象を収集中: " + root, (float)i / roots.Count);
                if (root.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                {
                    sceneCount++;
                }
                else if (root.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                {
                    prefabCount++;
                }

                targets.Add(root, null);

                var rootName = Path.GetFileName(root);
                foreach (var dependency in AssetDatabase.GetDependencies(root, true))
                {
                    if (dependency != root)
                    {
                        targets.Add(dependency, rootName);
                    }
                }
            }

            targets.Summary.Add(
                $"プロジェクト内の全 {sceneCount} シーン・全 {prefabCount} Prefab・全 {roots.Count - sceneCount - prefabCount} マテリアル");
        }

        /// <summary>シーン以外で、ファイルを直接読んで検査するもの。</summary>
        private static bool IsCheckedDependency(string path)
        {
            return path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) ||
                   path.EndsWith(".mat", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>ビルドを止めない警告の件数。</summary>
        private struct WarningCounts
        {
            public int UnusedOverride;
            public int UnusedMaterialProperty;
        }

        // ------------------------------------------------------------------
        // YAML ドキュメント
        // ------------------------------------------------------------------

        /// <summary>PrefabInstance のオーバーライドが Unity に適用されない (= 未使用) 理由。</summary>
        private enum UnusedOverrideReason
        {
            /// <summary>未使用ではない (または判定できない)。Missing として扱う。</summary>
            None,

            /// <summary>対象コンポーネントにそのプロパティが存在しない (フィールド名の変更・削除)。</summary>
            PropertyNotFound,

            /// <summary>対象コンポーネント / GameObject が元 Prefab から削除されている。</summary>
            TargetNotInSourcePrefab,

            /// <summary>対象コンポーネントがインスタンス側で Remove Component されている (m_RemovedComponents)。</summary>
            ComponentRemovedOnInstance,

            /// <summary>対象 (またはその親) の GameObject がインスタンス側で削除されている (m_RemovedGameObjects)。</summary>
            GameObjectRemovedOnInstance,
        }

        private sealed class MissingEntry
        {
            /// <summary>フィールド名 (配列の場合は "name[index]")。PrefabInstance のオーバーライドの場合は propertyPath。</summary>
            public string Key;

            public string Guid;

            /// <summary>PrefabInstance のオーバーライドが指す元 Prefab 内のコンポーネント fileID。それ以外は 0。</summary>
            public long TargetFileId;

            /// <summary>マテリアルのテクスチャ参照の場合のシェーダープロパティ名 (例: "_BaseMap")。それ以外は null。</summary>
            public string TexturePropertyName;
        }

        /// <summary>
        /// UnityEvent の呼び出し 1 件分のファイル上の値。
        /// PrefabInstance のオーバーライドとして読んだ場合は、上書きされたフィールドだけ Has* が true になる。
        /// </summary>
        private sealed class PersistentCallInfo
        {
            /// <summary>UnityEvent フィールドのパス。通常は "_entries[1].onClick"、オーバーライドでは Unity 表記 "_entries.Array.data[1].onClick"。</summary>
            public string EventPath;

            public int Index;

            /// <summary>オーバーライドの対象コンポーネント (元 Prefab 内 fileID)。それ以外は 0。</summary>
            public long OverrideTargetFileId;

            public bool HasTarget;
            public long TargetFileId;
            public string TargetGuid;

            public bool HasTargetTypeName;
            public string TargetTypeName;

            public bool HasMethodName;
            public string MethodName;

            public bool HasMode;
            public int Mode = -1;

            public bool HasObjectArgumentTypeName;
            public string ObjectArgumentTypeName;

            public void Set(string field, string rawValue, long objectFileId, string objectGuid)
            {
                switch (field)
                {
                    case "m_Target":
                        HasTarget = true;
                        TargetFileId = objectFileId;
                        TargetGuid = objectGuid;
                        break;
                    case "m_TargetAssemblyTypeName":
                        HasTargetTypeName = true;
                        TargetTypeName = UnquoteYamlScalar(rawValue);
                        break;
                    case "m_MethodName":
                        HasMethodName = true;
                        MethodName = UnquoteYamlScalar(rawValue);
                        break;
                    case "m_Mode":
                        HasMode = int.TryParse(UnquoteYamlScalar(rawValue), out Mode);
                        if (!HasMode)
                        {
                            Mode = -1;
                        }

                        break;
                    case "m_Arguments.m_ObjectArgumentAssemblyTypeName":
                        HasObjectArgumentTypeName = true;
                        ObjectArgumentTypeName = UnquoteYamlScalar(rawValue);
                        break;
                }
            }
        }

        private sealed class DocumentInfo
        {
            public int ClassId;
            public long FileId;
            public string Name;
            public long GameObjectFileId;
            public bool IsStripped;
            public long CorrespondingSourceFileId;
            public long PrefabInstanceFileId;

            /// <summary>Transform / RectTransform の親 Transform fileID。ルートは 0。</summary>
            public long FatherFileId;

            /// <summary>PrefabInstance の親 Transform fileID。ルートは 0。</summary>
            public long TransformParentFileId;

            /// <summary>PrefabInstance の元 Prefab GUID。</summary>
            public string SourcePrefabGuid;

            /// <summary>MonoBehaviour のスクリプト GUID。</summary>
            public string ScriptGuid;

            /// <summary>GameObject が持つコンポーネント fileID (Inspector 表示順)。</summary>
            public readonly List<long> ComponentFileIds = new List<long>();

            /// <summary>MonoBehaviour に保存されているユーザー定義フィールド名。</summary>
            public readonly List<string> FieldNames = new List<string>();

            /// <summary>PrefabInstance の m_Modifications による m_Name 上書き (元 Prefab 内 fileID → 名前)。</summary>
            public readonly Dictionary<long, string> NameOverrides = new Dictionary<long, string>();

            /// <summary>PrefabInstance でインスタンス側から削除された元 Prefab 内コンポーネントの fileID (m_RemovedComponents)。</summary>
            public readonly HashSet<long> RemovedComponentFileIds = new HashSet<long>();

            /// <summary>PrefabInstance でインスタンス側から削除された元 Prefab 内 GameObject の fileID (m_RemovedGameObjects)。</summary>
            public readonly HashSet<long> RemovedGameObjectFileIds = new HashSet<long>();

            public readonly List<MissingEntry> Missing = new List<MissingEntry>();

            /// <summary>このコンポーネントが持つ UnityEvent の呼び出し。PrefabInstance ではオーバーライドされた呼び出し。</summary>
            public readonly List<PersistentCallInfo> PersistentCalls = new List<PersistentCallInfo>();

            /// <summary>イベントパス・要素番号 (・オーバーライド対象) が一致する呼び出しを返す。無ければ追加する。</summary>
            public PersistentCallInfo GetOrAddPersistentCall(string eventPath, int index, long overrideTargetFileId)
            {
                foreach (var call in PersistentCalls)
                {
                    if (call.Index == index && call.OverrideTargetFileId == overrideTargetFileId && call.EventPath == eventPath)
                    {
                        return call;
                    }
                }

                var added = new PersistentCallInfo { EventPath = eventPath, Index = index, OverrideTargetFileId = overrideTargetFileId };
                PersistentCalls.Add(added);
                return added;
            }

            public bool IsTransform => ClassId == TransformClassId || ClassId == RectTransformClassId;
        }

        /// <summary>
        /// シーンまたは Prefab ファイルを 1 つ検査し、Missing の数を返す。
        /// 警告扱いにしたもの (未使用オーバーライドなど) の数は <paramref name="warnings"/> に加算する。
        /// </summary>
        private static int CheckYamlFile(string assetPath, bool isScene, List<string> usedByScenes, ref WarningCounts warnings)
        {
            var context = new FileContext(assetPath, isScene, ParseYamlFile(assetPath), usedByScenes);

            var count = 0;
            foreach (var doc in context.Documents)
            {
                foreach (var entry in doc.Missing)
                {
                    // 存在しない / 削除済みの対象へのオーバーライドは Unity が適用しない (Inspector にも出ない) ので、ビルドは止めずに警告のみ
                    var unusedReason = context.GetUnusedOverrideReason(doc, entry);
                    if (unusedReason != UnusedOverrideReason.None)
                    {
                        warnings.UnusedOverride++;
                        Debug.LogWarning(
                            context.BuildUnusedOverrideReport(doc, entry, unusedReason),
                            context.GetContextObject(doc, entry));
                        continue;
                    }

                    // 現在のシェーダーが使わないプロパティのテクスチャは描画に使われない (Inspector にも出ない) ので、ビルドは止めずに警告のみ
                    if (context.IsUnusedMaterialTexture(doc, entry))
                    {
                        warnings.UnusedMaterialProperty++;
                        Debug.LogWarning(context.BuildUnusedMaterialPropertyReport(doc, entry), context.GetContextObject(doc, entry));
                        continue;
                    }

                    count++;
                    Debug.LogError(context.BuildReport(doc, entry), context.GetContextObject(doc, entry));
                }

                foreach (var call in doc.PersistentCalls)
                {
                    var report = context.CheckPersistentCall(doc, call);
                    if (report == null)
                    {
                        continue;
                    }

                    count++;
                    Debug.LogError(report, context.GetContextObject(doc, call));
                }
            }

            return count;
        }

        private static List<DocumentInfo> ParseYamlFile(string assetPath)
        {
            var documents = new List<DocumentInfo>();
            DocumentInfo current = null;
            var pathTracker = new YamlPathTracker();
            long modificationTarget = 0;
            string modificationPropertyPath = null;
            Match modificationCallMatch = null;
            string legacyTexturePropertyName = null;

            foreach (var line in File.ReadLines(assetPath))
            {
                var header = DocumentHeaderRegex.Match(line);
                if (header.Success)
                {
                    FinalizeDocument(current);
                    current = new DocumentInfo
                    {
                        ClassId = int.Parse(header.Groups[1].Value),
                        FileId = long.Parse(header.Groups[2].Value),
                        IsStripped = line.TrimEnd().EndsWith("stripped"),
                    };
                    documents.Add(current);
                    pathTracker.Reset();
                    modificationTarget = 0;
                    modificationPropertyPath = null;
                    modificationCallMatch = null;
                    legacyTexturePropertyName = null;
                    continue;
                }

                if (current == null)
                {
                    continue;
                }

                switch (current.ClassId)
                {
                    case GameObjectClassId:
                    {
                        var name = NameRegex.Match(line);
                        if (name.Success)
                        {
                            current.Name = name.Groups[1].Value.Trim();
                        }

                        var component = ComponentListItemRegex.Match(line);
                        if (component.Success)
                        {
                            current.ComponentFileIds.Add(long.Parse(component.Groups[1].Value));
                        }

                        break;
                    }
                    case MonoBehaviourClassId:
                    {
                        var script = ScriptRegex.Match(line);
                        if (script.Success)
                        {
                            current.ScriptGuid = script.Groups[1].Value.ToLowerInvariant();
                        }

                        var topLevelKey = TopLevelKeyRegex.Match(line);
                        if (topLevelKey.Success && !StandardMonoBehaviourKeys.Contains(topLevelKey.Groups[1].Value))
                        {
                            current.FieldNames.Add(topLevelKey.Groups[1].Value);
                        }

                        break;
                    }
                    case PrefabInstanceClassId:
                    {
                        var target = ModificationTargetRegex.Match(line);
                        if (target.Success)
                        {
                            modificationTarget = long.Parse(target.Groups[1].Value);
                            modificationPropertyPath = null;
                            modificationCallMatch = null;
                        }

                        var propertyPath = ModificationPropertyPathRegex.Match(line);
                        if (propertyPath.Success)
                        {
                            modificationPropertyPath = UnquoteYamlScalar(propertyPath.Groups[1].Value);
                            var callMatch = PersistentCallOverridePathRegex.Match(modificationPropertyPath);
                            modificationCallMatch = callMatch.Success ? callMatch : null;
                        }

                        if (modificationPropertyPath == "m_Name")
                        {
                            var value = ModificationValueRegex.Match(line);
                            if (value.Success)
                            {
                                current.NameOverrides[modificationTarget] = UnquoteYamlScalar(value.Groups[1].Value);
                            }
                        }

                        // UnityEvent の呼び出しへのオーバーライド (m_Target は objectReference、それ以外は value に入る)
                        if (modificationCallMatch != null)
                        {
                            var field = modificationCallMatch.Groups[3].Value;
                            var call = current.GetOrAddPersistentCall(
                                modificationCallMatch.Groups[1].Value,
                                int.Parse(modificationCallMatch.Groups[2].Value),
                                modificationTarget);

                            var objectReference = ModificationObjectReferenceRegex.Match(line);
                            if (field == "m_Target" && objectReference.Success)
                            {
                                call.Set(field, null, long.Parse(objectReference.Groups[1].Value), NormalizeGuid(objectReference.Groups[2]));
                            }

                            var value = ModificationValueRegex.Match(line);
                            if (field != "m_Target" && value.Success)
                            {
                                call.Set(field, value.Groups[1].Value, 0, null);
                            }
                        }

                        var transformParent = TransformParentRegex.Match(line);
                        if (transformParent.Success)
                        {
                            current.TransformParentFileId = long.Parse(transformParent.Groups[1].Value);
                        }

                        var sourcePrefab = SourcePrefabRegex.Match(line);
                        if (sourcePrefab.Success)
                        {
                            current.SourcePrefabGuid = sourcePrefab.Groups[1].Value.ToLowerInvariant();
                        }

                        break;
                    }
                }

                if (current.IsTransform)
                {
                    var father = FatherRegex.Match(line);
                    if (father.Success)
                    {
                        current.FatherFileId = long.Parse(father.Groups[1].Value);
                    }
                }

                // 所属 GameObject / Prefab インスタンス情報
                var goRef = GameObjectRefRegex.Match(line);
                if (goRef.Success)
                {
                    current.GameObjectFileId = long.Parse(goRef.Groups[1].Value);
                }

                var sourceRef = CorrespondingSourceRegex.Match(line);
                if (sourceRef.Success)
                {
                    current.CorrespondingSourceFileId = long.Parse(sourceRef.Groups[1].Value);
                }

                var prefabRef = PrefabInstanceRefRegex.Match(line);
                if (prefabRef.Success)
                {
                    current.PrefabInstanceFileId = long.Parse(prefabRef.Groups[1].Value);
                }

                // キー追跡 (インデントから "_entries[1]._material" のような完全パスを組み立てる)
                pathTracker.Feed(line);
                var key = pathTracker.LeafKey;

                // UnityEvent の呼び出し (関数の存在確認はファイル全体を読んだ後に FileContext で行う)
                if (current.ClassId != PrefabInstanceClassId)
                {
                    var callMatch = PersistentCallPathRegex.Match(pathTracker.Path);
                    var lineValue = LineValueRegex.Match(line);
                    if (callMatch.Success && lineValue.Success)
                    {
                        var call = current.GetOrAddPersistentCall(callMatch.Groups[1].Value, int.Parse(callMatch.Groups[2].Value), 0);
                        var objectReference = ObjectReferenceValueRegex.Match(lineValue.Groups[1].Value);
                        call.Set(
                            callMatch.Groups[3].Value,
                            lineValue.Groups[1].Value,
                            objectReference.Success ? long.Parse(objectReference.Groups[1].Value) : 0,
                            objectReference.Success ? NormalizeGuid(objectReference.Groups[2]) : null);
                    }
                }

                // 旧形式のマテリアルはテクスチャのプロパティ名が別の行 ("first: name: _MainTex") にある
                if (current.ClassId == MaterialClassId && MaterialTextureLegacyNamePathRegex.IsMatch(pathTracker.Path))
                {
                    var lineValue = LineValueRegex.Match(line);
                    legacyTexturePropertyName = lineValue.Success ? UnquoteYamlScalar(lineValue.Groups[1].Value) : null;
                }

                if (current.ClassId == PrefabInstanceClassId &&
                    (key == RemovedComponentsKey || key == RemovedGameObjectsKey))
                {
                    var removed = RemovedObjectItemRegex.Match(line);
                    if (removed.Success)
                    {
                        var removedFileId = long.Parse(removed.Groups[1].Value);
                        (key == RemovedComponentsKey ? current.RemovedComponentFileIds : current.RemovedGameObjectFileIds)
                            .Add(removedFileId);
                    }
                }

                if (IgnoredKeys.Contains(key))
                {
                    continue;
                }

                // GUID 参照
                var guidMatch = GuidRegex.Match(line);
                if (!guidMatch.Success)
                {
                    continue;
                }

                var guid = guidMatch.Groups[1].Value.ToLowerInvariant();
                if (BuiltinGuids.Contains(guid))
                {
                    continue;
                }

                if (AssetExists(guid))
                {
                    continue;
                }

                var entry = new MissingEntry { Guid = guid };
                if (current.ClassId == PrefabInstanceClassId)
                {
                    if (key == "objectReference" && !string.IsNullOrEmpty(modificationPropertyPath))
                    {
                        // 元 Prefab は存在するが、オーバーライド値が消えたアセットを指している
                        entry.Key = modificationPropertyPath;
                        entry.TargetFileId = modificationTarget;
                    }
                    else
                    {
                        // m_Modifications の各 target と m_SourcePrefab は全て元 Prefab の GUID を指すので 1 件にまとめる
                        entry.Key = SourcePrefabKey;
                    }
                }
                else
                {
                    entry.Key = pathTracker.Path;

                    if (current.ClassId == MaterialClassId)
                    {
                        var texture = MaterialTexturePathRegex.Match(entry.Key);
                        if (texture.Success)
                        {
                            var propertyName = texture.Groups[1].Value;
                            entry.TexturePropertyName = propertyName == "second" ? legacyTexturePropertyName : propertyName;
                        }
                    }
                }

                // 1 行 = 1 参照なので原則そのまま全て報告する。
                // 例外として元 Prefab 欠落 (m_SourcePrefab) は同じ GUID が何十行も並ぶため 1 件にまとめる
                if (entry.Key == SourcePrefabKey)
                {
                    var duplicate = false;
                    foreach (var existing in current.Missing)
                    {
                        if (existing.Key == SourcePrefabKey && existing.Guid == entry.Guid)
                        {
                            duplicate = true;
                            break;
                        }
                    }

                    if (duplicate)
                    {
                        continue;
                    }
                }

                current.Missing.Add(entry);
            }

            FinalizeDocument(current);
            return documents;
        }

        private static string NormalizeGuid(Group group)
        {
            return group.Success ? group.Value.ToLowerInvariant() : null;
        }

        /// <summary>
        /// YAML スカラーのクォートを外す。Unity は "[" などを含む値をクォートして書く
        /// (例: propertyPath: 'm_Materials.Array.data[0]')。
        /// </summary>
        private static string UnquoteYamlScalar(string value)
        {
            value = value.Trim();
            if (value.Length >= 2)
            {
                if (value[0] == '\'' && value[value.Length - 1] == '\'')
                {
                    // シングルクォート内では '' が ' のエスケープ
                    return value.Substring(1, value.Length - 2).Replace("''", "'");
                }

                if (value[0] == '"' && value[value.Length - 1] == '"')
                {
                    return value.Substring(1, value.Length - 2).Replace("\\\"", "\"").Replace("\\\\", "\\");
                }
            }

            return value;
        }

        /// <summary>Unity 組み込みリソースや null を表す GUID か (小文字で渡す)。</summary>
        internal static bool IsBuiltinGuid(string guid)
        {
            return BuiltinGuids.Contains(guid);
        }

        /// <summary>
        /// GUID のアセットがプロジェクト内に実在するか。
        /// GUIDToAssetPath は削除済みアセットのパスも Editor を再起動するまで返し続けるため、
        /// OnlyExistingAssets で逆引きして実在を確かめる。
        /// </summary>
        internal static bool AssetExists(string guid)
        {
            var path = AssetDatabase.GUIDToAssetPath(guid);
            return !string.IsNullOrEmpty(path) &&
                   !string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets));
        }

        /// <summary>元 Prefab が消えている PrefabInstance では、同じ GUID を指すオーバーライド報告を m_SourcePrefab の 1 件に畳む。</summary>
        private static void FinalizeDocument(DocumentInfo doc)
        {
            if (doc == null || doc.ClassId != PrefabInstanceClassId)
            {
                return;
            }

            string missingSourceGuid = null;
            foreach (var entry in doc.Missing)
            {
                if (entry.Key == SourcePrefabKey)
                {
                    missingSourceGuid = entry.Guid;
                    break;
                }
            }

            if (missingSourceGuid == null)
            {
                return;
            }

            doc.Missing.RemoveAll(entry => entry.Key != SourcePrefabKey && entry.Guid == missingSourceGuid);
        }

        // ------------------------------------------------------------------
        // 元 Prefab の読み込みキャッシュ (Prefab インスタンス内オブジェクトの名前・階層解決用)
        // ------------------------------------------------------------------

        private static class PrefabAssetCache
        {
            private sealed class Info
            {
                public string AssetPath;
                public GameObject Root;

                /// <summary>LoadAllAssetsAtPath が null を返したオブジェクト (Missing Script のコンポーネントなど) があったか。</summary>
                public bool HasUnresolvedObjects;

                public readonly Dictionary<long, Object> ObjectsById = new Dictionary<long, Object>();
                public readonly Dictionary<long, GameObject> GameObjectsById = new Dictionary<long, GameObject>();
            }

            private static readonly Dictionary<string, Info> Cache = new Dictionary<string, Info>();

            public static void Clear()
            {
                Cache.Clear();
            }

            public static string GetPath(string guid)
            {
                return Get(guid)?.AssetPath;
            }

            /// <summary>
            /// 元 Prefab 内に <paramref name="localId"/> のオブジェクトが存在しないと言い切れるか。
            /// 元 Prefab を読めない場合や、解決できないオブジェクト (Missing Script など) を含む場合は判定できないので false。
            /// </summary>
            public static bool IsDefinitelyAbsent(string guid, long localId)
            {
                var info = Get(guid);
                if (info == null || info.Root == null || info.HasUnresolvedObjects)
                {
                    return false;
                }

                return !info.ObjectsById.ContainsKey(localId);
            }

            /// <summary>Prefab 内の fileID からオブジェクトを取得する。</summary>
            public static Object GetObject(string guid, long localId)
            {
                var info = Get(guid);
                if (info == null)
                {
                    return null;
                }

                return info.ObjectsById.TryGetValue(localId, out var obj) ? obj : null;
            }

            /// <summary>Prefab 内の fileID (GameObject または Transform) から GameObject を取得する。0 はルート。</summary>
            public static GameObject GetGameObject(string guid, long localId)
            {
                var info = Get(guid);
                if (info == null)
                {
                    return null;
                }

                if (localId == 0)
                {
                    return info.Root;
                }

                return info.GameObjectsById.TryGetValue(localId, out var go) ? go : null;
            }

            /// <summary>Prefab ルートから <paramref name="gameObject"/> までの (fileID, 名前) をルート側から順に返す。</summary>
            public static List<(long Id, string Name)> GetPathSegments(GameObject gameObject)
            {
                if (gameObject == null)
                {
                    return null;
                }

                var segments = new List<(long, string)>();
                var current = gameObject.transform;
                var depth = 0;
                while (current != null && depth++ < MaxPathDepth)
                {
                    AssetDatabase.TryGetGUIDAndLocalFileIdentifier(current.gameObject, out _, out long localId);
                    segments.Insert(0, (localId, current.gameObject.name));
                    current = current.parent;
                }

                return segments;
            }

            private static Info Get(string guid)
            {
                if (string.IsNullOrEmpty(guid))
                {
                    return null;
                }

                if (Cache.TryGetValue(guid, out var cached))
                {
                    return cached;
                }

                // 元 Prefab は .prefab のほか、モデル (.fbx) の場合もある
                Info info = null;
                var path = AssetDatabase.GUIDToAssetPath(guid);
                if (AssetExists(guid))
                {
                    info = new Info
                    {
                        AssetPath = path,
                        Root = AssetDatabase.LoadAssetAtPath<GameObject>(path),
                    };

                    foreach (var obj in AssetDatabase.LoadAllAssetsAtPath(path))
                    {
                        // スクリプトが Missing のコンポーネントは null で返る
                        if (obj == null)
                        {
                            info.HasUnresolvedObjects = true;
                            continue;
                        }

                        if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(obj, out _, out long localId))
                        {
                            continue;
                        }

                        info.ObjectsById[localId] = obj;
                        switch (obj)
                        {
                            case GameObject go:
                                info.GameObjectsById[localId] = go;
                                break;
                            case Transform transform:
                                info.GameObjectsById[localId] = transform.gameObject;
                                break;
                        }
                    }
                }

                Cache[guid] = info;
                return info;
            }
        }

        // ------------------------------------------------------------------
        // 1 ファイル分の解決・レポート生成
        // ------------------------------------------------------------------

        private sealed class FileContext
        {
            public readonly List<DocumentInfo> Documents;

            private readonly string _assetPath;
            private readonly bool _isScene;
            private readonly string _fileGuid;
            private readonly string _fileLabel;
            private readonly Object _mainAsset;
            private readonly bool _isSceneLoaded;
            private readonly List<string> _usedByScenes;
            private readonly Dictionary<long, DocumentInfo> _documentsById = new Dictionary<long, DocumentInfo>();
            private readonly Dictionary<long, DocumentInfo> _transformByGameObject = new Dictionary<long, DocumentInfo>();

            public FileContext(string assetPath, bool isScene, List<DocumentInfo> documents, List<string> usedByScenes)
            {
                Documents = documents;
                _assetPath = assetPath;
                _isScene = isScene;
                _fileGuid = AssetDatabase.AssetPathToGUID(assetPath);
                _fileLabel = Path.GetFileName(assetPath);
                _mainAsset = AssetDatabase.LoadMainAssetAtPath(assetPath);
                _isSceneLoaded = isScene && SceneManager.GetSceneByPath(assetPath).isLoaded;
                _usedByScenes = usedByScenes;

                foreach (var doc in documents)
                {
                    _documentsById[doc.FileId] = doc;
                    if (doc.IsTransform && doc.GameObjectFileId != 0)
                    {
                        _transformByGameObject[doc.GameObjectFileId] = doc;
                    }
                }
            }

            // ---- レポート ----

            public string BuildReport(DocumentInfo doc, MissingEntry entry)
            {
                if (doc.ClassId == PrefabInstanceClassId)
                {
                    return entry.Key == SourcePrefabKey
                        ? ReportMissingSourcePrefab(doc, entry)
                        : ReportMissingOverride(doc, entry);
                }

                if (doc.ClassId == MaterialClassId)
                {
                    return ReportMissingMaterialReference(doc, entry);
                }

                DocumentInfo owner;
                if (doc.ClassId == GameObjectClassId)
                {
                    owner = doc;
                }
                else if (!_documentsById.TryGetValue(doc.GameObjectFileId, out owner))
                {
                    owner = null;
                }

                var ownerPath = owner != null ? GetGameObjectPath(owner, 0) : $"(所属 GameObject 不明) &{doc.FileId}";
                var ordinal = GetComponentOrdinal(doc, owner);

                if (doc.ClassId == MonoBehaviourClassId && entry.Key == ScriptKey)
                {
                    return ReportMissingScript(doc, ownerPath, ordinal, entry);
                }

                return ReportMissingField(doc, ownerPath, ordinal, entry);
            }

            private string ReportMissingField(DocumentInfo doc, string ownerPath, string ordinal, MissingEntry entry)
            {
                var typeName = GetComponentTypeName(doc);
                var componentLabel = ordinal == null ? typeName : $"{typeName} ({ordinal})";
                var fieldTypeName = doc.ClassId == MonoBehaviourClassId ? GetFieldTypeName(doc.ScriptGuid, entry.Key) : null;
                var displayName = NicifyPropertyPath(entry.Key);

                string fix;
                if (doc.IsStripped)
                {
                    fix = $"この参照は Prefab インスタンス内のものです。元の Prefab ({GetSourcePrefabPath(doc)}) を開いて修正してください。";
                }
                else
                {
                    fix = $"{OpenInstruction} 上記 GameObject を選択し、Inspector の {typeName} にある「{displayName}」に" +
                          $"正しい{fieldTypeName ?? "アセット"}を設定し直すか、None に戻してください。";
                }

                return Compose(
                    $"[Missing] {_fileLabel} | {ownerPath} | {componentLabel} | {entry.Key}",
                    "ファイル: " + _assetPath,
                    DescribeUsedBy(),
                    "GameObject: " + ownerPath,
                    "コンポーネント: " + componentLabel,
                    "フィールド: " + DescribeField(entry.Key, displayName, fieldTypeName),
                    DescribeGuid(entry.Guid),
                    "対処: " + fix);
            }

            // ---- マテリアル ----

            private Material ResolveMaterial(DocumentInfo doc)
            {
                return ResolveObject(doc) as Material ?? _mainAsset as Material;
            }

            private string DescribeMaterial(Material material, DocumentInfo doc)
            {
                var name = material != null ? material.name : doc.Name ?? $"Material &{doc.FileId}";
                var shaderName = material != null && material.shader != null ? material.shader.name : "不明";
                return $"{name} (シェーダー: {shaderName})";
            }

            private string MaterialOpenInstruction => _isScene || !_assetPath.EndsWith(".mat", StringComparison.OrdinalIgnoreCase)
                ? $"{OpenInstruction} 該当マテリアルを選択し、"
                : $"Project ウィンドウで {_fileLabel} を選択し、";

            private string ReportMissingMaterialReference(DocumentInfo doc, MissingEntry entry)
            {
                var material = ResolveMaterial(doc);
                var materialLabel = DescribeMaterial(material, doc);

                if (entry.TexturePropertyName == null)
                {
                    // m_Shader / m_Parent (Material Variant の親) など、テクスチャ以外の参照
                    var displayName = SerializedFieldUtility.NicifyPropertyPath(entry.Key);
                    return Compose(
                        $"[Missing] {_fileLabel} | Material {materialLabel} | {entry.Key}",
                        "ファイル: " + _assetPath,
                        DescribeUsedBy(),
                        "マテリアル: " + materialLabel,
                        "フィールド: " + DescribeField(entry.Key, displayName, null),
                        DescribeGuid(entry.Guid),
                        $"対処: {MaterialOpenInstruction}Inspector の「{displayName}」に正しいアセットを設定し直してください。");
                }

                // Inspector に表示されるプロパティは、Inspector で探せるようにシェーダーでの表示名で案内する
                var propertyLabel = SerializedFieldUtility.GetMaterialPropertyLabel(material, entry.TexturePropertyName);
                var isHidden = SerializedFieldUtility.IsHiddenMaterialProperty(material, entry.TexturePropertyName);
                string propertyLine;
                if (isHidden)
                {
                    propertyLine = $"プロパティ: {propertyLabel} (Inspector に表示されないプロパティ)";
                }
                else if (propertyLabel != entry.TexturePropertyName)
                {
                    propertyLine = $"プロパティ: {propertyLabel} (シェーダー上の名前: {entry.TexturePropertyName})";
                }
                else
                {
                    propertyLine = "プロパティ: " + propertyLabel;
                }

                var repairGuide = $"{MenuPaths.OpenWindow} のウィンドウにある「{MaterialRepairSectionLabel}」では、" +
                                  "同じテクスチャを参照している全マテリアルを、まとめて置き換えるか None にできます (git の履歴から置き換えの候補を探します)。";
                var fix = isHidden
                    ? "対処: このプロパティは Inspector に表示されないため (シェーダー側で HideInInspector)、Inspector からは直せません。" + repairGuide
                    : $"対処: {MaterialOpenInstruction}Inspector の「{propertyLabel}」に正しいテクスチャを設定し直すか、None に戻してください。" + repairGuide;
                return Compose(
                    $"[Missing Texture] {_fileLabel} | Material {materialLabel} | {propertyLabel}",
                    "ファイル: " + _assetPath,
                    DescribeUsedBy(),
                    "マテリアル: " + materialLabel,
                    propertyLine,
                    $"参照先: GUID {entry.Guid} のテクスチャはプロジェクト内に存在しません (削除・移動・meta 再生成の可能性)",
                    fix);
            }

            /// <summary>現在のシェーダーが使わないプロパティのテクスチャ参照か (描画に使われないので警告のみにする)。</summary>
            public bool IsUnusedMaterialTexture(DocumentInfo doc, MissingEntry entry)
            {
                return doc.ClassId == MaterialClassId &&
                       entry.TexturePropertyName != null &&
                       SerializedFieldUtility.IsUnusedMaterialProperty(ResolveMaterial(doc), entry.TexturePropertyName);
            }

            public string BuildUnusedMaterialPropertyReport(DocumentInfo doc, MissingEntry entry)
            {
                var material = ResolveMaterial(doc);
                var materialLabel = DescribeMaterial(material, doc);
                return Compose(
                    $"[Unused Material Property] {_fileLabel} | Material {materialLabel} | {entry.TexturePropertyName} (現在のシェーダーが使わないプロパティ)",
                    "ファイル: " + _assetPath,
                    DescribeUsedBy(),
                    "マテリアル: " + materialLabel,
                    $"プロパティ: {entry.TexturePropertyName} は現在のシェーダーに存在しません (シェーダーを切り替える前の値が残っているもの)",
                    $"参照先: GUID {entry.Guid} のテクスチャはプロジェクト内に存在しません (削除・移動・meta 再生成の可能性)",
                    "影響: このプロパティは Inspector に表示されず描画にも使われないため、ビルドは止めません。",
                    $"対処: 消す場合は {MenuPaths.OpenWindow} のウィンドウにある「{MaterialRepairSectionLabel}」で参照を None にするか、" +
                    "マテリアルの Inspector 右上のメニュー (⋮) → Remove Unused Properties... を実行してください。");
            }

            // ---- UnityEvent ----

            /// <summary>
            /// UnityEvent の呼び出し 1 件を検証し、呼び出し先の関数が存在しなければレポートを返す。問題が無い / 判定できない場合は null。
            /// 呼び出し先の型はファイル内のドキュメント (MonoBehaviour はスクリプト、Prefab インスタンス内は元 Prefab) から解決し、
            /// 解決できない組み込みコンポーネントは m_TargetAssemblyTypeName を使う。
            /// </summary>
            public string CheckPersistentCall(DocumentInfo doc, PersistentCallInfo call)
            {
                return doc.ClassId == PrefabInstanceClassId
                    ? CheckPersistentCallOverride(doc, call)
                    : CheckOwnPersistentCall(doc, call);
            }

            private string CheckOwnPersistentCall(DocumentInfo doc, PersistentCallInfo call)
            {
                if (!call.HasTarget || call.TargetFileId == 0)
                {
                    return null;
                }

                var data = new SerializedFieldUtility.PersistentCallData
                {
                    TargetType = ResolveReferenceType(call.TargetFileId, call.TargetGuid, call.TargetTypeName),
                    MethodName = call.MethodName,
                    Mode = call.HasMode ? call.Mode : -1,
                    ObjectArgumentTypeName = call.ObjectArgumentTypeName,
                    EventType = SerializedFieldUtility.GetFieldType(ResolveLocalType(doc.FileId, null), call.EventPath),
                };

                if (!SerializedFieldUtility.IsMissingFunction(data))
                {
                    return null;
                }

                DocumentInfo owner;
                if (doc.ClassId == GameObjectClassId)
                {
                    owner = doc;
                }
                else if (!_documentsById.TryGetValue(doc.GameObjectFileId, out owner))
                {
                    owner = null;
                }

                var ownerPath = owner != null ? GetGameObjectPath(owner, 0) : $"(所属 GameObject 不明) &{doc.FileId}";
                var ordinal = GetComponentOrdinal(doc, owner);
                var typeName = GetComponentTypeName(doc);
                var componentLabel = ordinal == null ? typeName : $"{typeName} ({ordinal})";

                return ComposeMissingFunctionReport(
                    ownerPath,
                    "GameObject: " + ownerPath,
                    componentLabel,
                    typeName,
                    call.EventPath,
                    call.Index,
                    data,
                    DescribeReference(call.TargetFileId, call.TargetGuid),
                    "削除 (−) してください。",
                    null);
            }

            private string CheckPersistentCallOverride(DocumentInfo instance, PersistentCallInfo call)
            {
                // インスタンス側で削除したコンポーネント / GameObject へのオーバーライドは適用されないので検査しない
                if (instance.RemovedComponentFileIds.Contains(call.OverrideTargetFileId))
                {
                    return null;
                }

                var targetComponent = PrefabAssetCache.GetObject(instance.SourcePrefabGuid, call.OverrideTargetFileId) as Component;
                if (targetComponent == null || IsUnderRemovedGameObject(instance, targetComponent))
                {
                    return null;
                }

                // オーバーライドされていないフィールドは元 Prefab の値を使う
                Type baseTargetType = null;
                string baseMethodName = null;
                var baseMode = -1;
                string baseObjectArgumentTypeName = null;
                try
                {
                    using var serializedObject = new SerializedObject(targetComponent);
                    var baseCall = serializedObject.FindProperty(
                        $"{call.EventPath}.m_PersistentCalls.m_Calls.Array.data[{call.Index}]");
                    if (baseCall != null)
                    {
                        var baseTarget = baseCall.FindPropertyRelative("m_Target")?.objectReferenceValue;
                        baseTargetType = baseTarget != null ? baseTarget.GetType() : null;
                        baseMethodName = baseCall.FindPropertyRelative("m_MethodName")?.stringValue;
                        baseMode = baseCall.FindPropertyRelative("m_Mode")?.intValue ?? -1;
                        baseObjectArgumentTypeName =
                            baseCall.FindPropertyRelative("m_Arguments.m_ObjectArgumentAssemblyTypeName")?.stringValue;
                    }
                }
                catch (Exception)
                {
                    return null;
                }

                Type targetType;
                if (call.HasTarget)
                {
                    targetType = call.TargetFileId == 0 ? null : ResolveReferenceType(call.TargetFileId, call.TargetGuid, call.TargetTypeName);
                }
                else
                {
                    targetType = baseTargetType;
                }

                var data = new SerializedFieldUtility.PersistentCallData
                {
                    TargetType = targetType,
                    MethodName = call.HasMethodName ? call.MethodName : baseMethodName,
                    Mode = call.HasMode ? call.Mode : baseMode,
                    ObjectArgumentTypeName = call.HasObjectArgumentTypeName ? call.ObjectArgumentTypeName : baseObjectArgumentTypeName,
                    EventType = SerializedFieldUtility.GetFieldType(targetComponent.GetType(), call.EventPath),
                };

                if (!SerializedFieldUtility.IsMissingFunction(data))
                {
                    return null;
                }

                AssetDatabase.TryGetGUIDAndLocalFileIdentifier(targetComponent.gameObject, out _, out long gameObjectLocalId);
                var ownerPath = GetPrefabInstanceObjectPath(instance, gameObjectLocalId, 0);
                var typeName = targetComponent.GetType().Name;
                var ordinal = GetComponentOrdinal(targetComponent);
                var componentLabel = ordinal == null ? typeName : $"{typeName} ({ordinal})";
                var sourcePrefabPath = PrefabAssetCache.GetPath(instance.SourcePrefabGuid) ?? instance.SourcePrefabGuid;
                var targetDescription = call.HasTarget ? DescribeReference(call.TargetFileId, call.TargetGuid) : "(元 Prefab の値)";

                return ComposeMissingFunctionReport(
                    ownerPath,
                    $"GameObject: {ownerPath} (Prefab {sourcePrefabPath} のインスタンス)",
                    componentLabel,
                    typeName,
                    SerializedFieldUtility.ToDisplayPath(call.EventPath),
                    call.Index,
                    data,
                    targetDescription,
                    "削除 (−) するか、右クリック → Revert でオーバーライドを解除して Prefab の値に戻してください。",
                    " (Prefab インスタンスのオーバーライド値)");
            }

            private string ComposeMissingFunctionReport(
                string ownerPath,
                string gameObjectLine,
                string componentLabel,
                string typeName,
                string eventPath,
                int index,
                in SerializedFieldUtility.PersistentCallData data,
                string targetDescription,
                string fixSuffix,
                string headerSuffix)
            {
                var eventDisplayName = SerializedFieldUtility.NicifyPropertyPath(eventPath);
                var function = SerializedFieldUtility.DescribeFunction(data);
                var missingLabel = $"<Missing {data.TargetType?.Name}.{data.MethodName}>";

                return Compose(
                    $"[Missing Function] {_fileLabel} | {ownerPath} | {componentLabel} | {eventPath}[{index}] → {data.TargetType?.Name}.{data.MethodName}{headerSuffix}",
                    "ファイル: " + _assetPath,
                    DescribeUsedBy(),
                    gameObjectLine,
                    "コンポーネント: " + componentLabel,
                    $"イベント: {DescribeField(eventPath, eventDisplayName, null)} の {index + 1} 番目の呼び出し",
                    $"関数: {function} は呼び出し先の型 {data.TargetType?.FullName} に存在しません (関数名の変更・削除、引数の型の変更、public でなくなった等の可能性)",
                    targetDescription == null ? null : "呼び出し先: " + targetDescription,
                    $"対処: {OpenInstruction} 上記 GameObject を選択し、Inspector の {typeName} にある「{eventDisplayName}」で" +
                    $"「{missingLabel}」と表示されている呼び出しの関数を選び直すか、呼び出しを{fixSuffix}");
            }

            /// <summary>
            /// "{fileID: X, guid: G}" 形式の参照先の型を返す。参照先が None / Missing (別途報告済み) / 解決不能の場合は null。
            /// </summary>
            private Type ResolveReferenceType(long fileId, string guid, string fallbackTypeName)
            {
                if (fileId == 0)
                {
                    return null;
                }

                if (string.IsNullOrEmpty(guid) || guid == _fileGuid)
                {
                    return ResolveLocalType(fileId, fallbackTypeName);
                }

                if (BuiltinGuids.Contains(guid))
                {
                    return ParseType(fallbackTypeName);
                }

                if (!AssetExists(guid))
                {
                    return null;
                }

                var obj = PrefabAssetCache.GetObject(guid, fileId);
                return obj != null ? obj.GetType() : ParseType(fallbackTypeName);
            }

            /// <summary>このファイル内の fileID のオブジェクトの型を返す。Missing Script など解決できない場合は null。</summary>
            private Type ResolveLocalType(long fileId, string fallbackTypeName)
            {
                if (!_documentsById.TryGetValue(fileId, out var doc))
                {
                    return null;
                }

                if (doc.IsStripped)
                {
                    if (!_documentsById.TryGetValue(doc.PrefabInstanceFileId, out var instance))
                    {
                        return null;
                    }

                    var sourceObject = PrefabAssetCache.GetObject(instance.SourcePrefabGuid, doc.CorrespondingSourceFileId);
                    return sourceObject != null ? sourceObject.GetType() : null;
                }

                switch (doc.ClassId)
                {
                    case GameObjectClassId:
                        return typeof(GameObject);
                    case MonoBehaviourClassId:
                        // スクリプトが Missing の場合は Missing Script として報告済みなので null
                        return GetScriptClass(doc.ScriptGuid);
                }

                var resolved = ResolveObject(doc);
                return resolved != null ? resolved.GetType() : ParseType(fallbackTypeName);
            }

            private static Type ParseType(string assemblyQualifiedName)
            {
                return string.IsNullOrEmpty(assemblyQualifiedName) ? null : Type.GetType(assemblyQualifiedName, false);
            }

            /// <summary>UnityEvent の呼び出し先の表示用文字列 ("Root/Child &lt;Foo&gt;" やアセットパス)。</summary>
            private string DescribeReference(long fileId, string guid)
            {
                if (fileId == 0)
                {
                    return null;
                }

                if (!string.IsNullOrEmpty(guid) && guid != _fileGuid)
                {
                    var path = AssetDatabase.GUIDToAssetPath(guid);
                    var obj = PrefabAssetCache.GetObject(guid, fileId);
                    return obj != null ? $"{path} <{obj.GetType().Name}>" : path;
                }

                if (!_documentsById.TryGetValue(fileId, out var doc))
                {
                    return $"&{fileId}";
                }

                var typeName = ResolveLocalType(fileId, null)?.Name ?? GetComponentTypeName(doc);
                if (doc.IsStripped)
                {
                    if (!_documentsById.TryGetValue(doc.PrefabInstanceFileId, out var instance))
                    {
                        return $"(Prefab インスタンス内) &{fileId} <{typeName}>";
                    }

                    var sourceObject = PrefabAssetCache.GetObject(instance.SourcePrefabGuid, doc.CorrespondingSourceFileId);
                    var sourceGameObject = sourceObject switch
                    {
                        GameObject go => go,
                        Component component => component.gameObject,
                        _ => null,
                    };

                    long gameObjectLocalId = 0;
                    if (sourceGameObject != null)
                    {
                        AssetDatabase.TryGetGUIDAndLocalFileIdentifier(sourceGameObject, out _, out gameObjectLocalId);
                    }

                    return $"{GetPrefabInstanceObjectPath(instance, gameObjectLocalId, 0)} <{typeName}>";
                }

                if (doc.ClassId == GameObjectClassId)
                {
                    return $"{GetGameObjectPath(doc, 0)} <GameObject>";
                }

                return _documentsById.TryGetValue(doc.GameObjectFileId, out var owner)
                    ? $"{GetGameObjectPath(owner, 0)} <{typeName}>"
                    : $"&{fileId} <{typeName}>";
            }

            private string ReportMissingScript(DocumentInfo doc, string ownerPath, string ordinal, MissingEntry entry)
            {
                var position = ordinal ?? "位置不明";
                var fieldHint = doc.FieldNames.Count > 0
                    ? "手掛かり: このコンポーネントに保存されているフィールド名 = " + string.Join(", ", doc.FieldNames) +
                      " (どのスクリプトだったか推測できます)"
                    : "手掛かり: 保存されているフィールドはありません";

                string fix;
                if (doc.IsStripped)
                {
                    fix = $"このコンポーネントは Prefab インスタンス内のものです。元の Prefab ({GetSourcePrefabPath(doc)}) を開いて修正してください。";
                }
                else
                {
                    fix = $"{OpenInstruction} 上記 GameObject を選択し、Inspector で「Missing (Mono Script)」と表示されているコンポーネント ({position}) の" +
                          " Script 欄に正しいスクリプトを設定するか、右クリック → Remove Component で削除してください。";
                }

                return Compose(
                    $"[Missing Script] {_fileLabel} | {ownerPath} | {position} のコンポーネントのスクリプトが見つかりません",
                    "ファイル: " + _assetPath,
                    DescribeUsedBy(),
                    "GameObject: " + ownerPath,
                    $"コンポーネント: Inspector で「Missing (Mono Script)」と表示されるもの ({position})",
                    $"元スクリプト: GUID {entry.Guid} のスクリプトはプロジェクト内に存在しません (削除・移動・meta 再生成の可能性)",
                    fieldHint,
                    "対処: " + fix);
            }

            private string ReportMissingSourcePrefab(DocumentInfo instance, MissingEntry entry)
            {
                var ownerPath = GetPrefabInstanceObjectPath(instance, 0, 0);
                return Compose(
                    $"[Missing Prefab] {_fileLabel} | {ownerPath} | 元の Prefab アセットが存在しません",
                    "ファイル: " + _assetPath,
                    DescribeUsedBy(),
                    $"GameObject: {ownerPath} (Hierarchy で「Missing Prefab」と表示されます)",
                    $"参照先: GUID {entry.Guid} の Prefab はプロジェクト内に存在しません (削除・移動・meta 再生成の可能性)",
                    $"対処: {OpenInstruction} 上記オブジェクトを削除するか、元の Prefab アセットを復元してください。" +
                    " 別の Prefab で置き換える場合は、削除してから新しい Prefab を配置し直してください。");
            }

            private string ReportMissingOverride(DocumentInfo instance, MissingEntry entry)
            {
                var targetComponent = PrefabAssetCache.GetObject(instance.SourcePrefabGuid, entry.TargetFileId) as Component;
                var targetGameObject = targetComponent != null
                    ? targetComponent.gameObject
                    : PrefabAssetCache.GetGameObject(instance.SourcePrefabGuid, entry.TargetFileId);

                string ownerPath;
                if (targetGameObject != null)
                {
                    AssetDatabase.TryGetGUIDAndLocalFileIdentifier(targetGameObject, out _, out long gameObjectLocalId);
                    ownerPath = GetPrefabInstanceObjectPath(instance, gameObjectLocalId, 0);
                }
                else
                {
                    ownerPath = GetPrefabInstanceObjectPath(instance, 0, 0) + $"/(&{entry.TargetFileId})";
                }

                string typeName;
                string componentLabel;
                string fieldTypeName = null;
                if (targetComponent != null)
                {
                    typeName = targetComponent.GetType().Name;
                    var ordinal = GetComponentOrdinal(targetComponent);
                    componentLabel = ordinal == null ? typeName : $"{typeName} ({ordinal})";
                    fieldTypeName = GetSerializedPropertyTypeName(targetComponent, entry.Key);
                }
                else
                {
                    typeName = $"コンポーネント &{entry.TargetFileId}";
                    componentLabel = typeName;
                }

                var displayName = NicifyPropertyPath(entry.Key);
                var sourcePrefabPath = PrefabAssetCache.GetPath(instance.SourcePrefabGuid) ?? instance.SourcePrefabGuid;

                return Compose(
                    $"[Missing] {_fileLabel} | {ownerPath} | {componentLabel} | {entry.Key} (Prefab インスタンスのオーバーライド値)",
                    "ファイル: " + _assetPath,
                    DescribeUsedBy(),
                    $"GameObject: {ownerPath} (Prefab {sourcePrefabPath} のインスタンス)",
                    "コンポーネント: " + componentLabel,
                    "フィールド: " + DescribeField(entry.Key, displayName, fieldTypeName) + " ※インスタンス側で上書きされた値",
                    DescribeGuid(entry.Guid),
                    $"対処: {OpenInstruction} 上記 GameObject を選択し、Inspector の {typeName} にある「{displayName}」に" +
                    $"正しい{fieldTypeName ?? "アセット"}を設定し直すか、フィールドを右クリック → Revert でオーバーライドを解除して Prefab の値に戻してください。");
            }

            /// <summary>
            /// PrefabInstance のオーバーライドが Unity に適用されない (= 未使用) ものかを判定し、その理由を返す。
            /// 以下のオーバーライドは Unity が適用せず Inspector にも表示されないため、
            /// Inspector から設定し直しても消えず、参照先が消えたアセットでも実害がない。
            /// - 対象コンポーネントに存在しないプロパティ (フィールド名の変更・削除。例: Cinemachine 3 の
            ///   CinemachineVolumeSettings で FocusTarget → m_FocusTarget)
            /// - 元 Prefab から削除されたコンポーネント / GameObject
            /// - インスタンス側で Remove Component されたコンポーネント、削除された GameObject (とその子) 上のもの
            /// 判定できない場合 (元 Prefab を読めない / Missing Script を含む / SerializeReference) は None (= Missing 扱い) にする。
            /// </summary>
            public UnusedOverrideReason GetUnusedOverrideReason(DocumentInfo doc, MissingEntry entry)
            {
                if (doc.ClassId != PrefabInstanceClassId || entry.Key == SourcePrefabKey || entry.TargetFileId == 0)
                {
                    return UnusedOverrideReason.None;
                }

                if (doc.RemovedComponentFileIds.Contains(entry.TargetFileId))
                {
                    return UnusedOverrideReason.ComponentRemovedOnInstance;
                }

                var targetObject = PrefabAssetCache.GetObject(doc.SourcePrefabGuid, entry.TargetFileId);
                if (targetObject == null)
                {
                    return PrefabAssetCache.IsDefinitelyAbsent(doc.SourcePrefabGuid, entry.TargetFileId)
                        ? UnusedOverrideReason.TargetNotInSourcePrefab
                        : UnusedOverrideReason.None;
                }

                if (IsUnderRemovedGameObject(doc, targetObject))
                {
                    return UnusedOverrideReason.GameObjectRemovedOnInstance;
                }

                if (!(targetObject is Component target))
                {
                    return UnusedOverrideReason.None;
                }

                var propertyPath = entry.Key;
                if (propertyPath.StartsWith("managedReferences", StringComparison.Ordinal))
                {
                    return UnusedOverrideReason.None;
                }

                // 配列要素はインスタンス側でサイズが拡張されている場合があるため、配列プロパティ自体の存在だけを確認する
                var arrayIndex = propertyPath.IndexOf(".Array.data[", StringComparison.Ordinal);
                if (arrayIndex >= 0)
                {
                    propertyPath = propertyPath.Substring(0, arrayIndex);
                }

                try
                {
                    using var serializedObject = new SerializedObject(target);
                    return serializedObject.FindProperty(propertyPath) == null
                        ? UnusedOverrideReason.PropertyNotFound
                        : UnusedOverrideReason.None;
                }
                catch (Exception)
                {
                    return UnusedOverrideReason.None;
                }
            }

            /// <summary>対象オブジェクトの GameObject またはその親が、インスタンス側で削除 (m_RemovedGameObjects) されているか。</summary>
            private static bool IsUnderRemovedGameObject(DocumentInfo instance, Object targetObject)
            {
                if (instance.RemovedGameObjectFileIds.Count == 0)
                {
                    return false;
                }

                var gameObject = targetObject switch
                {
                    GameObject go => go,
                    Component component => component.gameObject,
                    _ => null,
                };

                var segments = PrefabAssetCache.GetPathSegments(gameObject);
                if (segments == null)
                {
                    return false;
                }

                foreach (var (id, _) in segments)
                {
                    if (instance.RemovedGameObjectFileIds.Contains(id))
                    {
                        return true;
                    }
                }

                return false;
            }

            public string BuildUnusedOverrideReport(DocumentInfo instance, MissingEntry entry, UnusedOverrideReason reason)
            {
                var targetObject = PrefabAssetCache.GetObject(instance.SourcePrefabGuid, entry.TargetFileId);
                var targetGameObject = targetObject switch
                {
                    GameObject go => go,
                    Component component => component.gameObject,
                    _ => null,
                };

                string ownerPath;
                if (targetGameObject != null)
                {
                    AssetDatabase.TryGetGUIDAndLocalFileIdentifier(targetGameObject, out _, out long gameObjectLocalId);
                    ownerPath = GetPrefabInstanceObjectPath(instance, gameObjectLocalId, 0);
                }
                else
                {
                    ownerPath = GetPrefabInstanceObjectPath(instance, 0, 0) + $"/(&{entry.TargetFileId})";
                }

                var typeName = targetObject != null ? targetObject.GetType().Name : $"コンポーネント &{entry.TargetFileId}";
                var sourcePrefabPath = PrefabAssetCache.GetPath(instance.SourcePrefabGuid) ?? instance.SourcePrefabGuid;
                var location = _isScene
                    ? $"シーン {_fileLabel} を開き、Hierarchy で上記 Prefab インスタンスのルートを右クリック"
                    : $"Prefab {_fileLabel} を開き、Hierarchy で上記 Prefab インスタンスのルートを右クリック";

                // Remove Unused Overrides は「存在しない対象 / プロパティ」へのオーバーライドを削除する。
                // インスタンス側で削除したコンポーネント / GameObject へのオーバーライドは削除されないが、
                // Missing の参照が None に置き換わるのでこの警告は出なくなる (Unity 6000.0 で確認)。
                var fix = $"対処: {location} → Prefab → Remove Unused Overrides";
                string summary;
                string detail;
                switch (reason)
                {
                    case UnusedOverrideReason.PropertyNotFound:
                        summary = "存在しないプロパティへのオーバーライド";
                        detail = $"プロパティ: {entry.Key} は {typeName} に存在しません (フィールド名の変更・削除で取り残されたオーバーライド)";
                        fix += " でファイルから削除できます。";
                        break;
                    case UnusedOverrideReason.TargetNotInSourcePrefab:
                        summary = "元 Prefab から削除された対象へのオーバーライド";
                        detail = $"対象: fileID {entry.TargetFileId} のオブジェクトは元 Prefab {sourcePrefabPath} に存在しません" +
                                 " (元 Prefab でコンポーネント / GameObject を削除した際に取り残されたオーバーライド)";
                        fix += " でファイルから削除できます。";
                        break;
                    case UnusedOverrideReason.ComponentRemovedOnInstance:
                        summary = "インスタンス側で削除したコンポーネントへのオーバーライド";
                        detail = $"対象: {typeName} はこのインスタンスで Remove Component されています" +
                                 " (削除前に設定したオーバーライドが取り残されたもの)";
                        fix += " を実行すると、オーバーライド自体は残りますが参照が None に置き換わり、この警告は出なくなります。";
                        break;
                    case UnusedOverrideReason.GameObjectRemovedOnInstance:
                        summary = "インスタンス側で削除した GameObject 上のオーバーライド";
                        detail = "対象: 上記 GameObject (またはその親) はこのインスタンスで削除されています" +
                                 " (削除前に設定したオーバーライドが取り残されたもの)";
                        fix += " を実行すると、オーバーライド自体は残りますが参照が None に置き換わり、この警告は出なくなります。";
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(reason), reason, null);
                }

                return Compose(
                    $"[Unused Override] {_fileLabel} | {ownerPath} | {typeName} | {entry.Key} ({summary})",
                    "ファイル: " + _assetPath,
                    DescribeUsedBy(),
                    $"GameObject: {ownerPath} (Prefab {sourcePrefabPath} のインスタンス)",
                    "コンポーネント: " + typeName,
                    detail,
                    DescribeGuid(entry.Guid),
                    "影響: このオーバーライドは Unity に適用されず Inspector にも表示されないため、ビルドは止めません。",
                    fix);
            }

            private string OpenInstruction => _isScene
                ? $"シーン {_fileLabel} を開いて"
                : $"Prefab {_fileLabel} を Project ウィンドウでダブルクリックして開き、";

            private string DescribeUsedBy()
            {
                if (_usedByScenes == null || _usedByScenes.Count == 0)
                {
                    return null;
                }

                if (_usedByScenes.Count <= MaxUsedByLabels)
                {
                    return "使用元: " + string.Join(", ", _usedByScenes);
                }

                return "使用元: " + string.Join(", ", _usedByScenes.GetRange(0, MaxUsedByLabels)) +
                       $" ほか {_usedByScenes.Count - MaxUsedByLabels} 件";
            }

            private static string DescribeGuid(string guid)
            {
                return $"参照先: GUID {guid} のアセットはプロジェクト内に存在しません (削除・移動・meta 再生成の可能性)";
            }

            private static string DescribeField(string key, string displayName, string fieldTypeName)
            {
                var text = key;
                if (!string.Equals(displayName, key, StringComparison.Ordinal))
                {
                    text += $" (Inspector 表示名: {displayName})";
                }

                if (!string.IsNullOrEmpty(fieldTypeName))
                {
                    text += $" / 型: {fieldTypeName}";
                }

                return text;
            }

            private static string Compose(string header, params string[] lines)
            {
                var builder = new StringBuilder(header);
                foreach (var line in lines)
                {
                    if (string.IsNullOrEmpty(line))
                    {
                        continue;
                    }

                    builder.Append('\n').Append("  ").Append(line);
                }

                return builder.ToString();
            }

            // ---- コンポーネント情報 ----

            private string GetComponentTypeName(DocumentInfo doc)
            {
                if (doc.ClassId == MonoBehaviourClassId)
                {
                    var scriptPath = string.IsNullOrEmpty(doc.ScriptGuid) ? null : AssetDatabase.GUIDToAssetPath(doc.ScriptGuid);
                    if (string.IsNullOrEmpty(scriptPath))
                    {
                        return "Missing Script";
                    }

                    var script = AssetDatabase.LoadAssetAtPath<MonoScript>(scriptPath);
                    var scriptClass = script != null ? script.GetClass() : null;
                    return scriptClass != null ? scriptClass.Name : Path.GetFileNameWithoutExtension(scriptPath);
                }

                if (ResolveObject(doc) is Component component)
                {
                    return component.GetType().Name;
                }

                return BuiltinClassNames.TryGetValue(doc.ClassId, out var name) ? name : $"ClassID {doc.ClassId}";
            }

            /// <summary>"上から N 番目 / 全 M 個" 形式。GameObject のコンポーネント一覧が取れない場合は null。</summary>
            private static string GetComponentOrdinal(DocumentInfo doc, DocumentInfo owner)
            {
                if (owner == null || owner == doc || owner.ComponentFileIds.Count == 0)
                {
                    return null;
                }

                var index = owner.ComponentFileIds.IndexOf(doc.FileId);
                return index < 0 ? null : $"上から {index + 1} 番目 / 全 {owner.ComponentFileIds.Count} 個";
            }

            private static string GetComponentOrdinal(Component component)
            {
                var components = component.gameObject.GetComponents<Component>();
                var index = Array.IndexOf(components, component);
                return index < 0 ? null : $"上から {index + 1} 番目 / 全 {components.Length} 個";
            }

            private static string GetFieldTypeName(string scriptGuid, string key)
            {
                return SerializedFieldUtility.GetFieldType(GetScriptClass(scriptGuid), key)?.Name;
            }

            /// <summary>スクリプト GUID からクラスを返す。スクリプトが存在しない / クラスを特定できない場合は null。</summary>
            private static Type GetScriptClass(string scriptGuid)
            {
                if (string.IsNullOrEmpty(scriptGuid))
                {
                    return null;
                }

                var scriptPath = AssetDatabase.GUIDToAssetPath(scriptGuid);
                if (string.IsNullOrEmpty(scriptPath))
                {
                    return null;
                }

                var script = AssetDatabase.LoadAssetAtPath<MonoScript>(scriptPath);
                return script != null ? script.GetClass() : null;
            }

            private static string GetSerializedPropertyTypeName(Component component, string propertyPath)
            {
                try
                {
                    using var serializedObject = new SerializedObject(component);
                    var property = serializedObject.FindProperty(propertyPath);
                    if (property == null || property.propertyType != SerializedPropertyType.ObjectReference)
                    {
                        return null;
                    }

                    // "PPtr<$Transform>" (スクリプトのフィールド) / "PPtr<Material>" (組み込み型) から型名だけを取り出す
                    var typeName = property.type;
                    if (typeName.StartsWith("PPtr<", StringComparison.Ordinal) && typeName.EndsWith(">", StringComparison.Ordinal))
                    {
                        typeName = typeName.Substring(5, typeName.Length - 6).TrimStart('$');
                    }

                    return typeName;
                }
                catch (Exception)
                {
                    return null;
                }
            }

            private static string NicifyPropertyPath(string propertyPath)
            {
                return SerializedFieldUtility.NicifyPropertyPath(propertyPath);
            }

            // ---- 階層パス ----

            /// <summary>GameObject ドキュメントの階層パス ("Root/Child/Leaf") を返す。</summary>
            private string GetGameObjectPath(DocumentInfo gameObject, int depth)
            {
                if (gameObject == null || depth > MaxPathDepth)
                {
                    return "?";
                }

                if (gameObject.IsStripped)
                {
                    return GetStrippedObjectPath(gameObject, depth);
                }

                var name = string.IsNullOrEmpty(gameObject.Name) ? $"GameObject &{gameObject.FileId}" : gameObject.Name;
                if (!_transformByGameObject.TryGetValue(gameObject.FileId, out var transform) || transform.FatherFileId == 0)
                {
                    return name;
                }

                var parentPath = GetTransformOwnerPath(transform.FatherFileId, depth + 1);
                return parentPath == null ? name : $"{parentPath}/{name}";
            }

            /// <summary>Transform ドキュメントの fileID から、その Transform を持つ GameObject の階層パスを返す。</summary>
            private string GetTransformOwnerPath(long transformFileId, int depth)
            {
                if (depth > MaxPathDepth || !_documentsById.TryGetValue(transformFileId, out var transform))
                {
                    return null;
                }

                if (transform.IsStripped)
                {
                    return GetStrippedObjectPath(transform, depth);
                }

                return _documentsById.TryGetValue(transform.GameObjectFileId, out var gameObject)
                    ? GetGameObjectPath(gameObject, depth + 1)
                    : null;
            }

            /// <summary>Prefab インスタンス内の (stripped) GameObject / Transform ドキュメントの階層パスを返す。</summary>
            private string GetStrippedObjectPath(DocumentInfo stripped, int depth)
            {
                _documentsById.TryGetValue(stripped.PrefabInstanceFileId, out var instance);
                if (instance == null)
                {
                    return $"(Prefab インスタンス内) &{stripped.FileId}";
                }

                return GetPrefabInstanceObjectPath(instance, stripped.CorrespondingSourceFileId, depth + 1);
            }

            /// <summary>
            /// PrefabInstance の元 Prefab 内 fileID (<paramref name="sourceLocalId"/>, 0 はルート) で示されるオブジェクトの、
            /// このファイル内での階層パスを返す。親側のパスはファイル内の Transform を辿り、Prefab 内のパスは元 Prefab を読んで解決する。
            /// </summary>
            private string GetPrefabInstanceObjectPath(DocumentInfo instance, long sourceLocalId, int depth)
            {
                string parentPath = null;
                if (instance.TransformParentFileId != 0 && depth <= MaxPathDepth)
                {
                    parentPath = GetTransformOwnerPath(instance.TransformParentFileId, depth + 1);
                }

                var sourceObject = PrefabAssetCache.GetGameObject(instance.SourcePrefabGuid, sourceLocalId);
                var segments = PrefabAssetCache.GetPathSegments(sourceObject);

                string innerPath;
                if (segments == null)
                {
                    // 元 Prefab を読めない (Missing など)。分かる範囲で名前を出す
                    var rootName = !string.IsNullOrEmpty(instance.Name) ? instance.Name
                        : instance.NameOverrides.Count > 0 ? GetFirstNameOverride(instance)
                        : $"PrefabInstance &{instance.FileId}";
                    innerPath = sourceLocalId == 0 ? rootName : $"{rootName}/(&{sourceLocalId})";
                }
                else
                {
                    var builder = new StringBuilder();
                    foreach (var (id, name) in segments)
                    {
                        if (builder.Length > 0)
                        {
                            builder.Append('/');
                        }

                        builder.Append(instance.NameOverrides.TryGetValue(id, out var overridden) ? overridden : name);
                    }

                    innerPath = builder.ToString();
                }

                return parentPath == null ? innerPath : $"{parentPath}/{innerPath}";
            }

            private static string GetFirstNameOverride(DocumentInfo instance)
            {
                foreach (var pair in instance.NameOverrides)
                {
                    return pair.Value;
                }

                return null;
            }

            private string GetSourcePrefabPath(DocumentInfo stripped)
            {
                if (_documentsById.TryGetValue(stripped.PrefabInstanceFileId, out var instance))
                {
                    var path = PrefabAssetCache.GetPath(instance.SourcePrefabGuid);
                    if (!string.IsNullOrEmpty(path))
                    {
                        return path;
                    }
                }

                return "パス不明";
            }

            // ---- 実オブジェクト解決 (Console クリック時のフォーカス用) ----

            /// <summary>ドキュメントに対応する実オブジェクトを返す。シーンは開かれている場合のみ、Prefab は常に解決を試みる。</summary>
            private Object ResolveObject(DocumentInfo doc)
            {
                if (_isScene)
                {
                    if (!_isSceneLoaded)
                    {
                        return null;
                    }

                    return doc.IsStripped
                        ? ResolveSceneObject(doc.CorrespondingSourceFileId, doc.PrefabInstanceFileId)
                        : ResolveSceneObject(doc.FileId, 0);
                }

                return PrefabAssetCache.GetObject(_fileGuid, doc.FileId);
            }

            private Object ResolveSceneObject(long targetId, long prefabInstanceId)
            {
                if (!GlobalObjectId.TryParse($"GlobalObjectId_V1-2-{_fileGuid}-{targetId}-{prefabInstanceId}", out var id))
                {
                    return null;
                }

                return GlobalObjectId.GlobalObjectIdentifierToObjectSlow(id);
            }

            public Object GetContextObject(DocumentInfo doc, PersistentCallInfo call)
            {
                return GetContextObject(doc, new MissingEntry { TargetFileId = call.OverrideTargetFileId });
            }

            public Object GetContextObject(DocumentInfo doc, MissingEntry entry)
            {
                Object resolved = null;
                if (doc.ClassId == PrefabInstanceClassId)
                {
                    if (_isScene && _isSceneLoaded && entry.TargetFileId != 0)
                    {
                        resolved = ResolveSceneObject(entry.TargetFileId, doc.FileId);
                    }
                }
                else
                {
                    resolved = ResolveObject(doc);
                    if (resolved == null && doc.GameObjectFileId != 0 && _documentsById.TryGetValue(doc.GameObjectFileId, out var owner))
                    {
                        resolved = ResolveObject(owner);
                    }
                }

                switch (resolved)
                {
                    case GameObject go:
                        return go;
                    case Component component:
                        return component.gameObject;
                    default:
                        return _mainAsset;
                }
            }
        }
    }
}
