using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace Hidano.MissingReferenceFinder.Editor
{
    /// <summary>
    /// マテリアルの Inspector に表示されないプロパティに残った、テクスチャの参照切れ (Missing) を修復する。
    /// - 現在のシェーダーが使わないプロパティ (シェーダーを切り替える前の値): Unity の Remove Unused Properties
    ///   (マテリアルの Inspector 右上のメニューにある機能) でプロパティごと削除する
    /// - シェーダーにはあるが [HideInInspector] のプロパティ (URP の _MainTex など): 参照を None にする
    /// Inspector に表示されるプロパティの参照切れは、正しいテクスチャを人が選ぶ必要があるので触らない。
    /// 対象は Assets 配下と、編集できるパッケージ (Embedded / Local) 内の .mat ファイル。
    /// </summary>
    internal static class MaterialPropertyRepair
    {
        private const string LogPrefix = "[MissingReferenceFinder]";
        private const string DialogTitle = "マテリアルの修復";
        private const string TexEnvsPath = "m_SavedProperties.m_TexEnvs";

        private static readonly Regex GuidRegex =
            new Regex(@"guid:\s*([0-9a-fA-F]{32})", RegexOptions.Compiled);

        /// <summary>Material.RemoveUnusedProperties (internal)。マテリアルのコンテキストメニュー "Remove Unused Properties..." の実体。</summary>
        private static readonly MethodInfo RemoveUnusedPropertiesMethod = typeof(Material).GetMethod(
            "RemoveUnusedProperties",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            Type.EmptyTypes,
            null);

        /// <summary>参照切れのテクスチャを持つマテリアル 1 つ分の内訳 (値はシェーダープロパティ名)。</summary>
        public sealed class Target
        {
            public string Path;
            public Material Material;

            /// <summary>現在のシェーダーに無いプロパティ。</summary>
            public readonly List<string> UnusedProperties = new List<string>();

            /// <summary>シェーダーにはあるが Inspector に表示されないプロパティ。</summary>
            public readonly List<string> HiddenProperties = new List<string>();

            /// <summary>Inspector に表示されるプロパティ。修復しない。</summary>
            public readonly List<string> VisibleProperties = new List<string>();

            public bool IsRepairable => UnusedProperties.Count > 0 || HiddenProperties.Count > 0;
        }

        [MenuItem(MenuPaths.MaterialRepairRun, false, MenuPaths.MaterialRepairRunPriority)]
        public static void RunInteractive()
        {
            // 候補はファイルから探すので、メモリ上の未保存の変更を先に書き出す
            AssetDatabase.SaveAssets();

            var targets = FindTargets();
            var repairable = targets.FindAll(target => target.IsRepairable);
            var unusedCount = 0;
            var hiddenCount = 0;
            var visibleCount = 0;
            foreach (var target in targets)
            {
                unusedCount += target.UnusedProperties.Count;
                hiddenCount += target.HiddenProperties.Count;
                visibleCount += target.VisibleProperties.Count;
            }

            var manualNote = visibleCount > 0
                ? $"\n\nInspector に表示されるプロパティの参照切れ {visibleCount} 件は自動では直しません。チェックのエラーログを見て、正しいテクスチャを設定し直してください。"
                : string.Empty;

            if (repairable.Count == 0)
            {
                EditorUtility.DisplayDialog(
                    DialogTitle,
                    "Inspector に表示されないプロパティのテクスチャ参照切れはありませんでした。" + manualNote,
                    "OK");
                return;
            }

            var confirmed = EditorUtility.DisplayDialog(
                DialogTitle,
                $"{repairable.Count} 個のマテリアルを修復します。\n\n" +
                $"・シェーダーが使わないプロパティの参照切れ: {unusedCount} 件\n" +
                "　→ Unity の Remove Unused Properties を実行します。そのマテリアルに残っている未使用プロパティ (テクスチャ以外も含む) が全て削除されます。\n" +
                $"・Inspector 非表示 (HideInInspector) のプロパティの参照切れ: {hiddenCount} 件\n" +
                "　→ 参照を None にします。\n\n" +
                "対象のマテリアルは Console に出力します。" + manualNote,
                "修復する",
                "キャンセル");
            if (!confirmed)
            {
                return;
            }

            Repair(repairable);
        }

        /// <summary>参照切れのテクスチャを持つマテリアルを探す。</summary>
        public static List<Target> FindTargets()
        {
            PackageAssetUtility.ClearCache();
            var targets = new List<Target>();
            var existsCache = new Dictionary<string, bool>();
            var paths = new List<string>();
            foreach (var path in AssetDatabase.GetAllAssetPaths())
            {
                if (!path.EndsWith(".mat", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var isInAssets = path.StartsWith("Assets/", StringComparison.Ordinal);
                var isInEditablePackage = path.StartsWith("Packages/", StringComparison.Ordinal) &&
                                          !PackageAssetUtility.IsInRemotePackage(path);
                if (isInAssets || isInEditablePackage)
                {
                    paths.Add(path);
                }
            }

            paths.Sort(StringComparer.Ordinal);

            try
            {
                for (var i = 0; i < paths.Count; i++)
                {
                    var path = paths[i];
                    EditorUtility.DisplayProgressBar(DialogTitle, path, (float)i / paths.Count);

                    // マテリアルを読み込むと参照先のテクスチャまで読み込まれるので、存在しない GUID を含むファイルだけに絞る
                    if (!ContainsMissingGuid(path, existsCache))
                    {
                        continue;
                    }

                    var material = AssetDatabase.LoadAssetAtPath<Material>(path);
                    if (material == null)
                    {
                        continue;
                    }

                    var target = Classify(path, material);
                    if (target != null)
                    {
                        targets.Add(target);
                    }
                }
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }

            return targets;
        }

        /// <summary>修復を実行して保存し、修復したマテリアルの数を返す。</summary>
        public static int Repair(List<Target> targets)
        {
            var repaired = 0;
            foreach (var target in targets)
            {
                if (!target.IsRepairable || target.Material == null)
                {
                    continue;
                }

                var material = target.Material;
                Undo.RegisterCompleteObjectUndo(material, "Repair Material Properties");

                var removedByUnity = false;
                if (target.UnusedProperties.Count > 0)
                {
                    removedByUnity = RemoveUnusedProperties(material);
                    if (!removedByUnity)
                    {
                        RemoveTexEnvs(material, target.UnusedProperties);
                    }
                }

                foreach (var propertyName in target.HiddenProperties)
                {
                    material.SetTexture(propertyName, null);
                }

                EditorUtility.SetDirty(material);
                repaired++;

                var details = new List<string>();
                if (target.UnusedProperties.Count > 0)
                {
                    details.Add(
                        (removedByUnity ? "未使用プロパティを削除 (Remove Unused Properties): " : "未使用プロパティの参照切れを削除: ") +
                        string.Join(", ", target.UnusedProperties));
                }

                if (target.HiddenProperties.Count > 0)
                {
                    details.Add("Inspector 非表示プロパティの参照を None に変更: " + string.Join(", ", target.HiddenProperties));
                }

                if (target.VisibleProperties.Count > 0)
                {
                    details.Add("未修復 (Inspector で設定し直してください): " + string.Join(", ", target.VisibleProperties));
                }

                Debug.Log($"{LogPrefix} マテリアルを修復しました: {target.Path}\n  " + string.Join("\n  ", details), material);
            }

            AssetDatabase.SaveAssets();
            Debug.Log($"{LogPrefix} マテリアルの修復完了: {repaired} 個");
            return repaired;
        }

        private static bool ContainsMissingGuid(string assetPath, Dictionary<string, bool> existsCache)
        {
            string text;
            try
            {
                text = File.ReadAllText(assetPath);
            }
            catch (IOException)
            {
                return false;
            }

            foreach (Match match in GuidRegex.Matches(text))
            {
                var guid = match.Groups[1].Value.ToLowerInvariant();
                if (!existsCache.TryGetValue(guid, out var exists))
                {
                    exists = MissingReferenceBuildCheck.IsBuiltinGuid(guid) || MissingReferenceBuildCheck.AssetExists(guid);
                    existsCache.Add(guid, exists);
                }

                if (!exists)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>参照切れのテクスチャをプロパティの種類ごとに分ける。参照切れが無ければ null。</summary>
        private static Target Classify(string path, Material material)
        {
            using var serializedObject = new SerializedObject(material);
            var texEnvs = serializedObject.FindProperty(TexEnvsPath);
            if (texEnvs == null || !texEnvs.isArray)
            {
                return null;
            }

            var target = new Target { Path = path, Material = material };
            for (var i = 0; i < texEnvs.arraySize; i++)
            {
                var element = texEnvs.GetArrayElementAtIndex(i);
                var propertyName = element.FindPropertyRelative("first")?.stringValue;
                var texture = element.FindPropertyRelative("second.m_Texture");
                if (string.IsNullOrEmpty(propertyName) || !SerializedFieldUtility.IsMissingReference(texture))
                {
                    continue;
                }

                if (SerializedFieldUtility.IsUnusedMaterialProperty(material, propertyName))
                {
                    target.UnusedProperties.Add(propertyName);
                }
                else if (SerializedFieldUtility.IsHiddenMaterialProperty(material, propertyName))
                {
                    target.HiddenProperties.Add(propertyName);
                }
                else
                {
                    target.VisibleProperties.Add(propertyName);
                }
            }

            var total = target.UnusedProperties.Count + target.HiddenProperties.Count + target.VisibleProperties.Count;
            return total > 0 ? target : null;
        }

        private static bool RemoveUnusedProperties(Material material)
        {
            if (RemoveUnusedPropertiesMethod == null)
            {
                return false;
            }

            try
            {
                RemoveUnusedPropertiesMethod.Invoke(material, null);
                return true;
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"{LogPrefix} Remove Unused Properties を実行できなかったため、参照切れのプロパティだけを削除します: {exception.Message}", material);
                return false;
            }
        }

        /// <summary>Remove Unused Properties が使えない場合の代替。指定したプロパティのテクスチャ要素だけを削除する。</summary>
        private static void RemoveTexEnvs(Material material, List<string> propertyNames)
        {
            using var serializedObject = new SerializedObject(material);
            var texEnvs = serializedObject.FindProperty(TexEnvsPath);
            if (texEnvs == null || !texEnvs.isArray)
            {
                return;
            }

            for (var i = texEnvs.arraySize - 1; i >= 0; i--)
            {
                var propertyName = texEnvs.GetArrayElementAtIndex(i).FindPropertyRelative("first")?.stringValue;
                if (propertyNames.Contains(propertyName))
                {
                    texEnvs.DeleteArrayElementAtIndex(i);
                }
            }

            serializedObject.ApplyModifiedPropertiesWithoutUndo();
        }
    }
}
