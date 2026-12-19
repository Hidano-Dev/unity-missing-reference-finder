using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace Hidano.MissingReferenceFinder.Editor
{
    /// <summary>
    /// マテリアルのテクスチャの参照切れ (Missing) を、存在しなくなったテクスチャ (GUID) ごとにまとめて修復する。
    /// .meta の削除・再生成でテクスチャの GUID が変わると、そのテクスチャを使う全マテリアルが同じ GUID で参照切れになるため、
    /// GUID 単位で「別のテクスチャに置き換える」か「None にする」かを選べるようにする。
    ///
    /// プロジェクトが git で管理されている場合は、履歴 (<see cref="GitGuidHistory"/>) から以前のパスを調べ、
    /// GUID が変わった後のテクスチャを置き換えの候補として提示する。
    ///
    /// 対象は Assets 配下と、編集できるパッケージ (Embedded / Local) 内の .mat ファイル。
    /// 一覧の表示と操作は <see cref="MissingReferenceFinderWindow"/> が行う。
    /// </summary>
    internal static class MaterialPropertyRepair
    {
        private const string LogPrefix = "[MissingReferenceFinder]";
        private const string ProgressTitle = "マテリアルのテクスチャ参照切れ";
        private const string TexEnvsPath = "m_SavedProperties.m_TexEnvs";

        private static readonly Regex GuidRegex =
            new Regex(@"guid:\s*([0-9a-fA-F]{32})", RegexOptions.Compiled);

        /// <summary>存在しなくなったテクスチャを参照しているマテリアル 1 つ分。</summary>
        public sealed class Usage
        {
            public string Path;
            public Material Material;

            /// <summary>参照しているプロパティの表示用ラベル (<see cref="SerializedFieldUtility.GetMaterialPropertyLabel"/>)。</summary>
            public readonly List<string> PropertyLabels = new List<string>();
        }

        /// <summary>存在しなくなったテクスチャ 1 つ分 (GUID 単位)。</summary>
        public sealed class LostTexture
        {
            public string Guid;
            public readonly List<Usage> Usages = new List<Usage>();

            /// <summary>Inspector に表示されるプロパティからは参照されていないか (HideInInspector か、現在のシェーダーが使わないプロパティのみ)。</summary>
            public bool IsHiddenOnly = true;

            /// <summary>git の履歴から分かった以前のパス。分からない場合は null。</summary>
            public string FormerPath;

            /// <summary>置き換え先。候補が見つかった場合はその候補が入っていて、ウィンドウで変更できる。</summary>
            public Texture Replacement;

            /// <summary>候補にした理由。候補が無い場合は、見つからなかった理由。</summary>
            public string CandidateNote;
        }

        public sealed class ScanResult
        {
            public readonly List<LostTexture> Textures = new List<LostTexture>();

            /// <summary>git の履歴を利用できたか。</summary>
            public bool GitAvailable;
        }

        /// <summary>テクスチャの参照切れがあるマテリアルを探し、存在しなくなったテクスチャごとにまとめる。</summary>
        public static ScanResult Find()
        {
            // 候補はファイルから探すので、メモリ上の未保存の変更を先に書き出す
            AssetDatabase.SaveAssets();
            PackageAssetUtility.ClearCache();

            var result = new ScanResult();
            try
            {
                var byGuid = new Dictionary<string, LostTexture>();
                var paths = CollectMaterialPaths();
                var existsCache = new Dictionary<string, bool>();
                for (var i = 0; i < paths.Count; i++)
                {
                    var path = paths[i];
                    EditorUtility.DisplayProgressBar(ProgressTitle, path, (float)i / paths.Count);

                    // マテリアルを読み込むと参照先のテクスチャまで読み込まれるので、存在しない GUID を含むファイルだけに絞る
                    if (!ContainsMissingGuid(path, existsCache))
                    {
                        continue;
                    }

                    var material = AssetDatabase.LoadAssetAtPath<Material>(path);
                    if (material != null)
                    {
                        CollectUsages(path, material, byGuid, result.Textures);
                    }
                }

                if (result.Textures.Count > 0)
                {
                    EditorUtility.DisplayProgressBar(ProgressTitle, "git の履歴から置き換えの候補を探しています...", 1f);
                    var history = GitGuidHistory.Find(Path.GetDirectoryName(Application.dataPath), byGuid.Keys);
                    result.GitAvailable = history != null;
                    if (history != null)
                    {
                        foreach (var lost in result.Textures)
                        {
                            ResolveCandidate(lost, history.TryGetValue(lost.Guid, out var record) ? record : null);
                        }
                    }
                }
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }

            return result;
        }

        /// <summary>
        /// <paramref name="lost"/> を参照している全プロパティを <paramref name="replacement"/> に置き換えて保存する (null なら None にする)。
        /// 変更したマテリアルの数を返す。
        /// </summary>
        public static int Replace(LostTexture lost, Texture replacement)
        {
            var changed = 0;
            foreach (var usage in lost.Usages)
            {
                if (usage.Material == null)
                {
                    continue;
                }

                using var serializedObject = new SerializedObject(usage.Material);
                var texEnvs = serializedObject.FindProperty(TexEnvsPath);
                if (texEnvs == null || !texEnvs.isArray)
                {
                    continue;
                }

                for (var i = 0; i < texEnvs.arraySize; i++)
                {
                    var texture = texEnvs.GetArrayElementAtIndex(i).FindPropertyRelative("second.m_Texture");
                    if (GetMissingGuid(texture) == lost.Guid)
                    {
                        texture.objectReferenceValue = replacement;
                    }
                }

                if (serializedObject.ApplyModifiedProperties())
                {
                    EditorUtility.SetDirty(usage.Material);
                    changed++;
                }
            }

            AssetDatabase.SaveAssets();

            var source = lost.FormerPath ?? $"GUID {lost.Guid}";
            var destination = replacement != null ? AssetDatabase.GetAssetPath(replacement) : "None";
            Debug.Log($"{LogPrefix} テクスチャの参照切れを修復しました: {source} → {destination} ({changed} マテリアル)", replacement);
            return changed;
        }

        private static List<string> CollectMaterialPaths()
        {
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
            return paths;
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

        private static void CollectUsages(string path, Material material, Dictionary<string, LostTexture> byGuid, List<LostTexture> textures)
        {
            using var serializedObject = new SerializedObject(material);
            var texEnvs = serializedObject.FindProperty(TexEnvsPath);
            if (texEnvs == null || !texEnvs.isArray)
            {
                return;
            }

            for (var i = 0; i < texEnvs.arraySize; i++)
            {
                var element = texEnvs.GetArrayElementAtIndex(i);
                var propertyName = element.FindPropertyRelative("first")?.stringValue;
                var guid = GetMissingGuid(element.FindPropertyRelative("second.m_Texture"));
                if (guid == null || string.IsNullOrEmpty(propertyName))
                {
                    continue;
                }

                if (!byGuid.TryGetValue(guid, out var lost))
                {
                    lost = new LostTexture { Guid = guid };
                    byGuid.Add(guid, lost);
                    textures.Add(lost);
                }

                var usage = lost.Usages.Count > 0 ? lost.Usages[lost.Usages.Count - 1] : null;
                if (usage == null || usage.Material != material)
                {
                    usage = new Usage { Path = path, Material = material };
                    lost.Usages.Add(usage);
                }

                usage.PropertyLabels.Add(SerializedFieldUtility.GetMaterialPropertyLabel(material, propertyName));
                if (!SerializedFieldUtility.IsUnusedMaterialProperty(material, propertyName) &&
                    !SerializedFieldUtility.IsHiddenMaterialProperty(material, propertyName))
                {
                    lost.IsHiddenOnly = false;
                }
            }
        }

        /// <summary>参照切れ (Missing) の参照が指している GUID (小文字)。参照切れでなければ null。</summary>
        private static string GetMissingGuid(SerializedProperty reference)
        {
            // 参照先が存在しなくても、instanceID からファイル上の GUID を引ける
            if (!SerializedFieldUtility.IsMissingReference(reference) ||
                !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(reference.objectReferenceInstanceIDValue, out var guid, out long _))
            {
                return null;
            }

            return guid.ToLowerInvariant();
        }

        /// <summary>
        /// 履歴から置き換えの候補を決める。確度の高い順に、
        /// GUID が書き換えられたアセット → 以前のパスに現在あるテクスチャ → 内容が同じファイル → 同名のテクスチャ (1 つだけの場合)。
        /// </summary>
        private static void ResolveCandidate(LostTexture lost, GitGuidHistory.Record record)
        {
            if (record == null)
            {
                lost.CandidateNote = "git の履歴にこの GUID が見つかりません (.meta がコミットされていなかった可能性)";
                return;
            }

            lost.FormerPath = record.FormerPath;

            var replacedPath = record.ReplacedByGuid != null && MissingReferenceBuildCheck.AssetExists(record.ReplacedByGuid)
                ? AssetDatabase.GUIDToAssetPath(record.ReplacedByGuid)
                : null;
            if (TrySetCandidate(lost, replacedPath, "同じファイルの GUID が書き換えられています") ||
                TrySetCandidate(lost, record.FormerPath, "以前と同じパスにテクスチャがあります (GUID が変わっています)") ||
                TrySetCandidate(lost, record.SameContentPath, "内容が同じファイルが別のパスにあります (移動・名前変更)"))
            {
                return;
            }

            var sameNamePaths = FindTexturesByName(Path.GetFileNameWithoutExtension(record.FormerPath));
            if (sameNamePaths.Count == 1)
            {
                TrySetCandidate(lost, sameNamePaths[0], "同名のテクスチャが別のパスにあります (内容は異なります)");
            }
            else
            {
                lost.CandidateNote = sameNamePaths.Count == 0
                    ? "以前のファイルに当たるテクスチャが見つかりません (削除された可能性)"
                    : $"同名のテクスチャが {sameNamePaths.Count} 個あるため、候補を絞れません";
            }
        }

        private static bool TrySetCandidate(LostTexture lost, string path, string note)
        {
            var texture = string.IsNullOrEmpty(path) ? null : AssetDatabase.LoadAssetAtPath<Texture>(path);
            if (texture == null)
            {
                return false;
            }

            lost.Replacement = texture;
            lost.CandidateNote = note;
            return true;
        }

        private static List<string> FindTexturesByName(string name)
        {
            var paths = new List<string>();
            foreach (var guid in AssetDatabase.FindAssets("t:Texture " + name))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                if (string.Equals(Path.GetFileNameWithoutExtension(path), name, StringComparison.OrdinalIgnoreCase) &&
                    !paths.Contains(path))
                {
                    paths.Add(path);
                }
            }

            return paths;
        }
    }
}
