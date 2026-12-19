using System.Collections.Generic;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Hidano.MissingReferenceFinder.Editor
{
    /// <summary>
    /// シーン内のコンポーネントを走査し、Serialize されたオブジェクト参照の Missing / None を Console に出力する。
    /// あわせて UnityEvent の関数参照切れと、コンポーネントが参照するマテリアルのテクスチャ参照切れも検出する。
    /// ログは 1 パラメータ 1 行で出力し、context に GameObject (マテリアルの場合はマテリアル) を渡すので
    /// Console でクリックすると Hierarchy / Project 上でハイライトされる。
    /// <see cref="MissingReferenceFinderWindow"/> から呼び出す。
    /// ビルド時のチェックはシーンファイルを直接読む <see cref="MissingReferenceBuildCheck"/> が担当する。
    /// </summary>
    public static class MissingReferenceScanner
    {
        public struct Options
        {
            /// <summary>None (未設定) も報告するか。</summary>
            public bool ReportNone;

            /// <summary>
            /// None の報告を MonoBehaviour に限るか。false の場合は Renderer や Camera などの組み込みコンポーネントの None も報告する。
            /// Missing はビルド時のチェック (<see cref="MissingReferenceBuildCheck"/>) と同じく、この設定に関わらず全コンポーネントで報告する。
            /// </summary>
            public bool MonoBehaviourOnly;

            /// <summary>非アクティブな GameObject も対象にするか。</summary>
            public bool IncludeInactive;

            /// <summary>コンポーネントが参照するマテリアルのテクスチャも検査するか。</summary>
            public bool CheckMaterials;

            /// <summary>
            /// リモートパッケージ (<see cref="PackageAssetUtility.IsInRemotePackage"/>) 内のアセットが持つ Missing を無視するか。
            /// パッケージ内の Prefab のインスタンスが元 Prefab から引き継いだ値と、パッケージ内のマテリアルが対象。
            /// シーン上で設定した値 (オーバーライド) は対象外。
            /// </summary>
            public bool IgnoreRemotePackages;

            /// <summary>進捗バーを表示するか。</summary>
            public bool ShowProgressBar;
        }

        public struct Result
        {
            public int ComponentCount;
            public int MissingCount;
            public int MissingScriptCount;
            public int MissingFunctionCount;
            public int MaterialCount;
            public int MissingTextureCount;

            /// <summary>シェーダーが使っていないプロパティのテクスチャ参照切れ (警告のみ)。</summary>
            public int UnusedTextureCount;

            public int NoneCount;

            /// <summary>Missing 参照・Missing Script・関数参照切れ・テクスチャ参照切れが 1 件でもあれば true。</summary>
            public bool HasMissing => MissingCount > 0 || MissingScriptCount > 0 || MissingFunctionCount > 0 || MissingTextureCount > 0;

            public void Add(in Result other)
            {
                ComponentCount += other.ComponentCount;
                MissingCount += other.MissingCount;
                MissingScriptCount += other.MissingScriptCount;
                MissingFunctionCount += other.MissingFunctionCount;
                MaterialCount += other.MaterialCount;
                MissingTextureCount += other.MissingTextureCount;
                UnusedTextureCount += other.UnusedTextureCount;
                NoneCount += other.NoneCount;
            }
        }

        /// <summary>
        /// Unity が内部管理用に持つ参照フィールド。ユーザーが設定するものではないので検査対象から除外する。
        /// </summary>
        private static readonly HashSet<string> IgnoredPropertyPaths = new HashSet<string>
        {
            "m_Script",
            "m_GameObject",
            "m_CorrespondingSourceObject",
            "m_PrefabInstance",
            "m_PrefabAsset",
            "m_EditorClassIdentifier",
        };

        private const string PersistentCallsSuffix = ".m_PersistentCalls.m_Calls";
        private const string TexEnvsPath = "m_SavedProperties.m_TexEnvs";

        /// <summary>Prefab の入れ子・Variant を元へ辿る際の無限ループ防止用。</summary>
        private const int MaxPrefabDepth = 32;

        /// <summary>現在ロードされている全シーンを走査する。</summary>
        public static Result ScanLoadedScenes(in Options options)
        {
            var total = new Result();
            var materials = new Dictionary<Material, GameObject>();
            try
            {
                for (var sceneIndex = 0; sceneIndex < SceneManager.sceneCount; sceneIndex++)
                {
                    var scene = SceneManager.GetSceneAt(sceneIndex);
                    if (!scene.isLoaded)
                    {
                        continue;
                    }

                    total.Add(ScanSceneComponents(scene, options, materials));
                }

                total.Add(ScanMaterials(materials, options));
            }
            finally
            {
                if (options.ShowProgressBar)
                {
                    EditorUtility.ClearProgressBar();
                }
            }

            return total;
        }

        /// <summary>指定したシーンを走査する。</summary>
        public static Result ScanScene(Scene scene, in Options options)
        {
            var materials = new Dictionary<Material, GameObject>();
            try
            {
                var result = ScanSceneComponents(scene, options, materials);
                result.Add(ScanMaterials(materials, options));
                return result;
            }
            finally
            {
                if (options.ShowProgressBar)
                {
                    EditorUtility.ClearProgressBar();
                }
            }
        }

        public static string FormatSummary(string prefix, in Result result, bool includeNone)
        {
            var summary = new StringBuilder();
            summary.Append(prefix).Append(" 検査完了: ");
            summary.Append(result.ComponentCount).Append(" コンポーネント");
            if (result.MaterialCount > 0)
            {
                summary.Append(" / ").Append(result.MaterialCount).Append(" マテリアル");
            }

            summary.Append(" / Missing ").Append(result.MissingCount).Append(" 件");
            summary.Append(" / Missing Script ").Append(result.MissingScriptCount).Append(" 件");
            summary.Append(" / Missing Function ").Append(result.MissingFunctionCount).Append(" 件");
            summary.Append(" / Missing Texture ").Append(result.MissingTextureCount).Append(" 件");
            if (result.UnusedTextureCount > 0)
            {
                summary.Append(" / 未使用プロパティのテクスチャ参照切れ ").Append(result.UnusedTextureCount).Append(" 件 (警告)");
            }

            if (includeNone)
            {
                summary.Append(" / None ").Append(result.NoneCount).Append(" 件");
            }

            return summary.ToString();
        }

        /// <summary>シーン内のコンポーネントを走査し、参照されているマテリアルを <paramref name="materials"/> に集める。</summary>
        private static Result ScanSceneComponents(Scene scene, in Options options, Dictionary<Material, GameObject> materials)
        {
            var result = new Result();
            var roots = scene.GetRootGameObjects();

            for (var rootIndex = 0; rootIndex < roots.Length; rootIndex++)
            {
                var root = roots[rootIndex];
                if (options.ShowProgressBar)
                {
                    EditorUtility.DisplayProgressBar(
                        "Missing Reference Finder",
                        $"{scene.name} : {root.name}",
                        (float)rootIndex / roots.Length);
                }

                var components = root.GetComponentsInChildren<Component>(true);
                foreach (var component in components)
                {
                    // component が null なのはスクリプト自体が Missing になっているケース。
                    // GetComponentsInChildren では所属 GameObject を辿れないため、GameObject 単位で別途検出する。
                    if (component == null)
                    {
                        continue;
                    }

                    if (!options.IncludeInactive && !component.gameObject.activeInHierarchy)
                    {
                        continue;
                    }

                    // Missing はビルド時のチェックと同じく全コンポーネントで報告する。None だけ MonoBehaviour に絞れる
                    var reportNone = options.ReportNone && (!options.MonoBehaviourOnly || component is MonoBehaviour);
                    result.ComponentCount++;
                    ScanComponent(
                        component,
                        reportNone,
                        options.IgnoreRemotePackages,
                        options.CheckMaterials ? materials : null,
                        ref result);
                }

                result.MissingScriptCount += ReportMissingScripts(root, options.IgnoreRemotePackages);
            }

            return result;
        }

        private static void ScanComponent(
            Component component,
            bool reportNone,
            bool ignoreRemotePackages,
            Dictionary<Material, GameObject> materials,
            ref Result result)
        {
            using var serializedObject = new SerializedObject(component);
            var property = serializedObject.GetIterator();

            var enterChildren = true;
            while (property.Next(enterChildren))
            {
                enterChildren = true;

                // 文字列の子要素へは潜らない
                if (property.propertyType == SerializedPropertyType.String)
                {
                    enterChildren = false;
                }

                if (property.isArray && property.propertyPath.EndsWith(PersistentCallsSuffix))
                {
                    ScanPersistentCalls(component, property, reportNone, ignoreRemotePackages, ref result);
                }

                if (property.propertyType != SerializedPropertyType.ObjectReference)
                {
                    continue;
                }

                if (IgnoredPropertyPaths.Contains(property.propertyPath))
                {
                    continue;
                }

                var value = property.objectReferenceValue;
                if (value != null)
                {
                    if (materials != null && value is Material material && !materials.ContainsKey(material))
                    {
                        materials.Add(material, component.gameObject);
                    }

                    continue;
                }

                // 参照先の instanceID が残っているのに解決できない = Missing
                var isMissing = property.objectReferenceInstanceIDValue != 0;
                if (isMissing)
                {
                    if (ignoreRemotePackages && IsValueOwnedByRemotePackage(component, property.propertyPath))
                    {
                        continue;
                    }

                    result.MissingCount++;
                    Debug.LogError(FormatMessage("Missing", component, property), component.gameObject);
                }
                else if (reportNone)
                {
                    result.NoneCount++;
                    Debug.LogWarning(FormatMessage("None", component, property), component.gameObject);
                }
            }
        }

        /// <summary>UnityEvent の m_PersistentCalls.m_Calls を走査し、呼び出し先の関数が存在しないものを報告する。</summary>
        private static void ScanPersistentCalls(
            Component component,
            SerializedProperty calls,
            bool reportNone,
            bool ignoreRemotePackages,
            ref Result result)
        {
            var eventPath = calls.propertyPath.Substring(0, calls.propertyPath.Length - PersistentCallsSuffix.Length);
            var eventType = SerializedFieldUtility.GetFieldType(component.GetType(), eventPath);
            var eventLabel = SerializedFieldUtility.ToDisplayPath(eventPath);

            for (var i = 0; i < calls.arraySize; i++)
            {
                var call = calls.GetArrayElementAtIndex(i);
                var target = call.FindPropertyRelative("m_Target")?.objectReferenceValue;

                // 呼び出し先が None / Missing の場合は通常の参照チェックで報告される
                if (target == null)
                {
                    continue;
                }

                var data = new SerializedFieldUtility.PersistentCallData
                {
                    TargetType = target.GetType(),
                    MethodName = call.FindPropertyRelative("m_MethodName")?.stringValue,
                    Mode = call.FindPropertyRelative("m_Mode")?.intValue ?? -1,
                    ObjectArgumentTypeName = call.FindPropertyRelative("m_Arguments.m_ObjectArgumentAssemblyTypeName")?.stringValue,
                    EventType = eventType,
                };

                if (string.IsNullOrEmpty(data.MethodName))
                {
                    if (reportNone)
                    {
                        result.NoneCount++;
                        Debug.LogWarning(
                            $"[None] {GetHierarchyPath(component.gameObject)} <{component.GetType().Name}> " +
                            $"{eventLabel}[{i}] の関数が未設定です (No Function)",
                            component.gameObject);
                    }

                    continue;
                }

                if (!SerializedFieldUtility.IsMissingFunction(data))
                {
                    continue;
                }

                if (ignoreRemotePackages && IsValueOwnedByRemotePackage(component, call.propertyPath + ".m_MethodName"))
                {
                    continue;
                }

                result.MissingFunctionCount++;
                Debug.LogError(
                    $"[Missing Function] {GetHierarchyPath(component.gameObject)} <{component.GetType().Name}> " +
                    $"{eventLabel}[{i}] → {SerializedFieldUtility.DescribeFunction(data)} が {DescribeObject(target)} に存在しません",
                    component.gameObject);
            }
        }

        /// <summary>マテリアルの保存済みテクスチャを走査し、参照先が消えているものを報告する。</summary>
        private static Result ScanMaterials(Dictionary<Material, GameObject> materials, in Options options)
        {
            var result = new Result();
            var index = 0;
            foreach (var pair in materials)
            {
                var material = pair.Key;
                if (options.ShowProgressBar)
                {
                    EditorUtility.DisplayProgressBar("Missing Reference Finder", material.name, (float)index++ / materials.Count);
                }

                if (options.IgnoreRemotePackages && PackageAssetUtility.IsInRemotePackage(AssetDatabase.GetAssetPath(material)))
                {
                    continue;
                }

                result.MaterialCount++;
                ScanMaterial(material, pair.Value, ref result);
            }

            return result;
        }

        private static void ScanMaterial(Material material, GameObject firstUser, ref Result result)
        {
            using var serializedObject = new SerializedObject(material);
            var texEnvs = serializedObject.FindProperty(TexEnvsPath);
            if (texEnvs == null || !texEnvs.isArray)
            {
                return;
            }

            var materialPath = AssetDatabase.GetAssetPath(material);
            var materialLabel = string.IsNullOrEmpty(materialPath) ? material.name : materialPath;
            var shaderName = material.shader != null ? material.shader.name : "シェーダーなし";
            var usedBy = firstUser != null ? $" (使用箇所の例: {GetHierarchyPath(firstUser)})" : string.Empty;

            for (var i = 0; i < texEnvs.arraySize; i++)
            {
                var element = texEnvs.GetArrayElementAtIndex(i);
                var propertyName = element.FindPropertyRelative("first")?.stringValue;
                var texture = element.FindPropertyRelative("second.m_Texture");
                if (!SerializedFieldUtility.IsMissingReference(texture))
                {
                    continue;
                }

                var propertyLabel = SerializedFieldUtility.DescribeMaterialProperty(material, propertyName);
                if (SerializedFieldUtility.IsUnusedMaterialProperty(material, propertyName))
                {
                    // シェーダー切り替え前のプロパティ。Inspector に表示されず描画にも使われないので警告のみ
                    result.UnusedTextureCount++;
                    Debug.LogWarning(
                        $"[Unused Material Property] {materialLabel} <{shaderName}> {propertyLabel} のテクスチャが見つかりません" +
                        $" (現在のシェーダーでは使われないプロパティのため影響はありません){usedBy}",
                        material);
                    continue;
                }

                var hidden = SerializedFieldUtility.IsHiddenMaterialProperty(material, propertyName)
                    ? " ※Inspector 非表示のプロパティ"
                    : string.Empty;
                result.MissingTextureCount++;
                Debug.LogError(
                    $"[Missing Texture] {materialLabel} <{shaderName}> {propertyLabel}{hidden} のテクスチャが見つかりません{usedBy}",
                    material);
            }
        }

        /// <summary>
        /// コンポーネントのプロパティの値を保持しているアセットが、リモートパッケージ内にあるか。
        /// Prefab インスタンスでオーバーライドしていない値は元 Prefab が保持しているので、入れ子・Variant を元へ辿って判定する。
        /// シーン上で設定した値は false。
        /// </summary>
        private static bool IsValueOwnedByRemotePackage(Object target, string propertyPath)
        {
            var current = target;
            for (var depth = 0; depth < MaxPrefabDepth; depth++)
            {
                var source = PrefabUtility.GetCorrespondingObjectFromSource(current);
                if (source == null)
                {
                    break;
                }

                using (var serializedObject = new SerializedObject(current))
                {
                    var property = serializedObject.FindProperty(propertyPath);
                    if (property == null || property.prefabOverride)
                    {
                        break;
                    }
                }

                current = source;
            }

            return PackageAssetUtility.IsInRemotePackage(AssetDatabase.GetAssetPath(current));
        }

        /// <summary>GameObject の Missing Script が、リモートパッケージ内の Prefab に元からあるものか。</summary>
        private static bool IsMissingScriptOwnedByRemotePackage(GameObject gameObject)
        {
            var current = gameObject;
            for (var depth = 0; depth < MaxPrefabDepth; depth++)
            {
                var source = PrefabUtility.GetCorrespondingObjectFromSource(current);
                if (source == null || GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(source) == 0)
                {
                    break;
                }

                current = source;
            }

            return PackageAssetUtility.IsInRemotePackage(AssetDatabase.GetAssetPath(current));
        }

        private static int ReportMissingScripts(GameObject root, bool ignoreRemotePackages)
        {
            var count = 0;
            var transforms = root.GetComponentsInChildren<Transform>(true);
            foreach (var transform in transforms)
            {
                var gameObject = transform.gameObject;
                var missing = GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(gameObject);
                if (missing > 0 && ignoreRemotePackages && IsMissingScriptOwnedByRemotePackage(gameObject))
                {
                    continue;
                }

                for (var i = 0; i < missing; i++)
                {
                    count++;
                    Debug.LogError(
                        $"[Missing Script] {GetHierarchyPath(gameObject)} にスクリプトが見つからないコンポーネントがあります。",
                        gameObject);
                }
            }

            return count;
        }

        private static string FormatMessage(string kind, Component component, SerializedProperty property)
        {
            // "PPtr<$Transform>" (スクリプトのフィールド) / "PPtr<Material>" (組み込み型) から型名だけを取り出す
            var typeName = property.type;
            if (typeName.StartsWith("PPtr<") && typeName.EndsWith(">"))
            {
                typeName = typeName.Substring(5, typeName.Length - 6).TrimStart('$');
            }

            return $"[{kind}] {GetHierarchyPath(component.gameObject)} <{component.GetType().Name}> " +
                   $"{property.propertyPath} ({typeName})";
        }

        /// <summary>UnityEvent の呼び出し先の表示用文字列。</summary>
        private static string DescribeObject(Object target)
        {
            switch (target)
            {
                case GameObject go when go.scene.IsValid():
                    return $"{GetHierarchyPath(go)} <GameObject>";
                case Component component when component.gameObject.scene.IsValid():
                    return $"{GetHierarchyPath(component.gameObject)} <{component.GetType().Name}>";
                default:
                {
                    var path = AssetDatabase.GetAssetPath(target);
                    return $"{(string.IsNullOrEmpty(path) ? target.name : path)} <{target.GetType().Name}>";
                }
            }
        }

        private static string GetHierarchyPath(GameObject gameObject)
        {
            var path = new StringBuilder(gameObject.name);
            var parent = gameObject.transform.parent;
            while (parent != null)
            {
                path.Insert(0, '/').Insert(0, parent.name);
                parent = parent.parent;
            }

            return $"{gameObject.scene.name}:{path}";
        }
    }
}
