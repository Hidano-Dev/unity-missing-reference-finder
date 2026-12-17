using System;
using System.Collections.Generic;
using UnityEditor;
#if HIDANO_MRF_ADDRESSABLES
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.AddressableAssets.Settings.GroupSchemas;
#endif

namespace Hidano.MissingReferenceFinder.Editor
{
    /// <summary>
    /// <see cref="MissingReferenceBuildCheck"/> が検査の起点にするアセット (Build Settings のシーン以外) を集める。
    /// - Resources フォルダ内のアセット (Editor フォルダ配下を除く。Player ビルドに含まれないため)
    /// - Addressables のグループのエントリ (Include In Build が有効なグループのみ。com.unity.addressables がある場合)
    /// 起点そのものと、その依存のうち .unity / .prefab / .mat がファイル検査の対象になる。
    /// </summary>
    internal static class BuildCheckTargets
    {
        private const string IncludeResourcesPrefsKey = "Hidano.MissingReferenceBuildCheck.IncludeResources";
        private const string IncludeAddressablesPrefsKey = "Hidano.MissingReferenceBuildCheck.IncludeAddressables";

        /// <summary>同じ使用元ラベルを持つ起点アセットのまとまり。</summary>
        public sealed class Source
        {
            /// <summary>ログの「使用元」に出すラベル (例: "Resources", "Addressables: Default Local Group")。</summary>
            public string Label;

            public readonly List<string> Roots = new List<string>();
        }

        /// <summary>Resources フォルダ内のアセットも検査するか。</summary>
        public static bool IncludeResources
        {
            get => EditorPrefs.GetBool(IncludeResourcesPrefsKey, true);
            set => EditorPrefs.SetBool(IncludeResourcesPrefsKey, value);
        }

        /// <summary>Addressables のグループのアセットも検査するか。</summary>
        public static bool IncludeAddressables
        {
            get => EditorPrefs.GetBool(IncludeAddressablesPrefsKey, true);
            set => EditorPrefs.SetBool(IncludeAddressablesPrefsKey, value);
        }

        /// <summary>このプロジェクトに Addressables パッケージが入っているか。</summary>
        public static bool AddressablesAvailable
        {
            get
            {
#if HIDANO_MRF_ADDRESSABLES
                return true;
#else
                return false;
#endif
            }
        }

        /// <summary>Assets 配下の Resources フォルダ内のアセット (フォルダ自体と Editor フォルダ配下は除く)。</summary>
        public static Source CollectResources()
        {
            var source = new Source { Label = "Resources" };
            foreach (var path in AssetDatabase.GetAllAssetPaths())
            {
                if (!path.StartsWith("Assets/", StringComparison.Ordinal) || !IsInResourcesFolder(path))
                {
                    continue;
                }

                if (AssetDatabase.IsValidFolder(path))
                {
                    continue;
                }

                source.Roots.Add(path);
            }

            source.Roots.Sort(StringComparer.Ordinal);
            return source;
        }

        /// <summary>パスの途中に "Resources" フォルダがあり、"Editor" フォルダ配下ではないか。</summary>
        private static bool IsInResourcesFolder(string path)
        {
            var segments = path.Split('/');
            var inResources = false;

            // 末尾はファイル名なので除く
            for (var i = 0; i < segments.Length - 1; i++)
            {
                if (string.Equals(segments[i], "Editor", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (string.Equals(segments[i], "Resources", StringComparison.OrdinalIgnoreCase))
                {
                    inResources = true;
                }
            }

            return inResources;
        }

        /// <summary>
        /// Addressables のグループごとのエントリ (フォルダエントリは中のアセットに展開)。
        /// 対象は Include In Build が有効な Bundled Asset Group のみ。Built In Data グループ (Resources と Build Settings のシーン) は
        /// 別途検査しているので除く。Addressables が無い / 設定が未作成の場合は空。
        /// </summary>
        public static List<Source> CollectAddressables()
        {
            var sources = new List<Source>();
#if HIDANO_MRF_ADDRESSABLES
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings == null)
            {
                return sources;
            }

            foreach (var group in settings.groups)
            {
                if (group == null || group.HasSchema<PlayerDataGroupSchema>())
                {
                    continue;
                }

                var bundled = group.GetSchema<BundledAssetGroupSchema>();
                if (bundled == null || !bundled.IncludeInBuild)
                {
                    continue;
                }

                var entries = new List<AddressableAssetEntry>();
                group.GatherAllAssets(entries, true, true, false);

                var source = new Source { Label = $"Addressables: {group.Name}" };
                var seen = new HashSet<string>();
                foreach (var entry in entries)
                {
                    var path = entry.AssetPath;
                    if (string.IsNullOrEmpty(path) || AssetDatabase.IsValidFolder(path) || !seen.Add(path))
                    {
                        continue;
                    }

                    source.Roots.Add(path);
                }

                if (source.Roots.Count > 0)
                {
                    source.Roots.Sort(StringComparer.Ordinal);
                    sources.Add(source);
                }
            }
#endif
            return sources;
        }
    }
}
