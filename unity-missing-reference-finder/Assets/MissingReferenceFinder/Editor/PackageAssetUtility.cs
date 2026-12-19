using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.PackageManager;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace Hidano.MissingReferenceFinder.Editor
{
    /// <summary>
    /// リモートパッケージ (レジストリ / Git / tarball / 組み込み。Library/PackageCache に展開され、プロジェクト側で編集できないもの) の判定と、
    /// その中のアセットが持つ Missing を無視する設定。
    /// </summary>
    internal static class PackageAssetUtility
    {
        private const string IgnoreRemotePackagesPrefsKey = "Hidano.MissingReferenceBuildCheck.IgnoreRemotePackages";
        private const string PackagesPrefix = "Packages/";

        /// <summary>パッケージ名 → リモートパッケージか。</summary>
        private static readonly Dictionary<string, bool> Cache = new Dictionary<string, bool>();

        /// <summary>リモートパッケージ内のアセットが持つ Missing を無視するか。既定は false (報告する)。</summary>
        public static bool IgnoreRemotePackages
        {
            get => EditorPrefs.GetBool(IgnoreRemotePackagesPrefsKey, false);
            set => EditorPrefs.SetBool(IgnoreRemotePackagesPrefsKey, value);
        }

        /// <summary>パッケージの構成が変わっている場合に備え、検査の開始時に呼ぶ。</summary>
        public static void ClearCache()
        {
            Cache.Clear();
        }

        /// <summary>アセットがリモートパッケージ内にあるか。Assets 配下と、Embedded / Local (フォルダ参照) のパッケージは false。</summary>
        public static bool IsInRemotePackage(string assetPath)
        {
            if (string.IsNullOrEmpty(assetPath) || !assetPath.StartsWith(PackagesPrefix, StringComparison.Ordinal))
            {
                return false;
            }

            var nameEnd = assetPath.IndexOf('/', PackagesPrefix.Length);
            var packageName = nameEnd < 0
                ? assetPath.Substring(PackagesPrefix.Length)
                : assetPath.Substring(PackagesPrefix.Length, nameEnd - PackagesPrefix.Length);
            if (Cache.TryGetValue(packageName, out var cached))
            {
                return cached;
            }

            var info = PackageInfo.FindForAssetPath(assetPath);
            var isRemote = info != null && IsRemoteSource(info.source);
            Cache[packageName] = isRemote;
            return isRemote;
        }

        private static bool IsRemoteSource(PackageSource source)
        {
            switch (source)
            {
                case PackageSource.Registry:
                case PackageSource.Git:
                case PackageSource.LocalTarball:
                case PackageSource.BuiltIn:
                    return true;
                default:
                    // Embedded (Packages フォルダ内) と Local (file: のフォルダ参照) はプロジェクト側で編集できる
                    return false;
            }
        }
    }
}
