using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Hidano.MissingReferenceFinder.Editor
{
    /// <summary>
    /// プロジェクトが git で管理されている場合に、存在しなくなった GUID が以前どのアセットのものだったかを履歴から調べる。
    /// .meta の削除・再生成で GUID が変わってしまったアセットの、現在の居場所を探す手掛かりにする。
    ///
    /// 調べるのは現在のブランチの履歴 (HEAD から辿れるコミット) で、.meta から GUID の行が消えた最新のコミットを使う。
    /// git が無い / git 管理されていない / コミットが無い場合は何も返さない。
    /// </summary>
    internal static class GitGuidHistory
    {
        /// <summary>GUID 1 つ分の履歴。</summary>
        public sealed class Record
        {
            /// <summary>この GUID を持っていたアセットの以前のパス (プロジェクトのルートからの相対パス。例: "Assets/Textures/Foo.png")。</summary>
            public string FormerPath;

            /// <summary>同じ .meta の中で GUID が書き換えられていた場合の、書き換え後の GUID。それ以外は null。</summary>
            public string ReplacedByGuid;

            /// <summary>以前のファイルと内容が同じファイルの現在のパス (移動・名前変更されたもの)。無ければ null。</summary>
            public string SameContentPath;

            /// <summary>GUID の行が消えたコミット。</summary>
            public string Commit;
        }

        /// <summary>1 回の git log で調べる GUID の数。コマンドラインの長さの上限 (Windows で約 32,000 文字) に収める。</summary>
        private const int GuidsPerQuery = 200;

        private const int LogTimeoutMilliseconds = 120_000;
        private const int QueryTimeoutMilliseconds = 30_000;

        private const string CommitPrefix = "commit\t";
        private const string OldFilePrefix = "--- a/";
        private const string MetaExtension = ".meta";

        // 例: "-guid: 0123456789abcdef0123456789abcdef" (削除された行) / "+guid: ..." (追加された行)
        private static readonly Regex GuidLineRegex =
            new Regex(@"^([-+])guid:\s*([0-9a-fA-F]{32})\s*$", RegexOptions.Compiled);

        // 例: "100644 0123...cdef 0\tAssets/Textures/Foo.png"
        private static readonly Regex IndexEntryRegex =
            new Regex(@"^\d+ ([0-9a-f]{40,64}) \d+\t(.*)$", RegexOptions.Compiled | RegexOptions.Singleline);

        // 例: "0123...cdef blob 1234"
        private static readonly Regex BlobRegex =
            new Regex(@"^([0-9a-f]{40,64}) blob \d+$", RegexOptions.Compiled);

        /// <summary>
        /// <paramref name="guids"/> (小文字) のうち、履歴に見つかったものを GUID → 履歴で返す。
        /// git の履歴を利用できない場合は null。
        /// </summary>
        public static Dictionary<string, Record> Find(string projectRoot, ICollection<string> guids)
        {
            var records = new Dictionary<string, Record>();
            var pending = new List<string>(guids);
            for (var start = 0; start < pending.Count; start += GuidsPerQuery)
            {
                var chunk = pending.GetRange(start, Math.Min(GuidsPerQuery, pending.Count - start));

                // -G は追加・削除された行が正規表現に一致するコミットだけを新しい順に返す。
                // --relative でプロジェクトのルートより下だけを対象にし、パスもルートからの相対にする
                // (Unity プロジェクトがリポジトリのサブディレクトリにある場合のため)。
                var arguments =
                    "-c core.quotepath=false log --relative --no-renames --diff-filter=DM -p -U0 --format=commit%x09%H " +
                    $"\"-G^guid: ({string.Join("|", chunk)})\" -- \"*{MetaExtension}\"";
                if (!TryRunGit(projectRoot, arguments, null, LogTimeoutMilliseconds, out var log))
                {
                    return null;
                }

                ParseLog(log, new HashSet<string>(chunk), records);
            }

            FindSameContentFiles(projectRoot, records);
            return records;
        }

        /// <summary>git log -p の出力から、対象の GUID の行が消えた箇所を拾う。新しいコミットから順に並んでいるので、最初に見つけたものを採用する。</summary>
        private static void ParseLog(string log, HashSet<string> guids, Dictionary<string, Record> records)
        {
            string commit = null;
            string metaPath = null;
            Record removedInThisFile = null;

            foreach (var rawLine in log.Split('\n'))
            {
                var line = rawLine.TrimEnd('\r');
                if (line.StartsWith(CommitPrefix, StringComparison.Ordinal))
                {
                    commit = line.Substring(CommitPrefix.Length);
                    metaPath = null;
                    removedInThisFile = null;
                    continue;
                }

                if (line.StartsWith("diff --git ", StringComparison.Ordinal))
                {
                    metaPath = null;
                    removedInThisFile = null;
                    continue;
                }

                if (metaPath == null)
                {
                    // 空白を含むパスには、git が末尾にタブを付ける
                    if (line.StartsWith(OldFilePrefix, StringComparison.Ordinal))
                    {
                        metaPath = line.Substring(OldFilePrefix.Length).TrimEnd('\t');
                    }

                    continue;
                }

                var match = GuidLineRegex.Match(line);
                if (!match.Success)
                {
                    continue;
                }

                var guid = match.Groups[2].Value.ToLowerInvariant();
                if (match.Groups[1].Value == "-")
                {
                    removedInThisFile = null;
                    if (guids.Contains(guid) && !records.ContainsKey(guid) &&
                        metaPath.EndsWith(MetaExtension, StringComparison.OrdinalIgnoreCase))
                    {
                        removedInThisFile = new Record
                        {
                            FormerPath = metaPath.Substring(0, metaPath.Length - MetaExtension.Length),
                            Commit = commit,
                        };
                        records.Add(guid, removedInThisFile);
                    }
                }
                else if (removedInThisFile != null)
                {
                    removedInThisFile.ReplacedByGuid = guid;
                    removedInThisFile = null;
                }
            }
        }

        /// <summary>
        /// GUID が消える直前のファイルと内容が同じファイルを、現在追跡されているファイルから探す。
        /// .meta を置いたままファイルだけを移動・名前変更した場合 (移動先で新しい GUID が振られる) の移動先が見つかる。
        /// </summary>
        private static void FindSameContentFiles(string projectRoot, Dictionary<string, Record> records)
        {
            if (records.Count == 0)
            {
                return;
            }

            // GUID が消える直前のコミットでの、ファイルの内容 (blob) のハッシュを調べる
            var ordered = new List<Record>(records.Values);
            var request = new StringBuilder();
            foreach (var record in ordered)
            {
                request.Append(record.Commit).Append("^:./").Append(record.FormerPath).Append('\n');
            }

            if (!TryRunGit(projectRoot, "cat-file --batch-check", request.ToString(), QueryTimeoutMilliseconds, out var blobs))
            {
                return;
            }

            var recordsByBlob = new Dictionary<string, List<Record>>();
            var blobLines = blobs.Split('\n');
            for (var i = 0; i < ordered.Count && i < blobLines.Length; i++)
            {
                var match = BlobRegex.Match(blobLines[i].TrimEnd('\r'));
                if (!match.Success)
                {
                    continue;
                }

                if (!recordsByBlob.TryGetValue(match.Groups[1].Value, out var sameBlob))
                {
                    sameBlob = new List<Record>();
                    recordsByBlob.Add(match.Groups[1].Value, sameBlob);
                }

                sameBlob.Add(ordered[i]);
            }

            if (recordsByBlob.Count == 0 ||
                !TryRunGit(projectRoot, "-c core.quotepath=false ls-files -s -z", null, QueryTimeoutMilliseconds, out var index))
            {
                return;
            }

            foreach (var entry in index.Split('\0'))
            {
                var match = IndexEntryRegex.Match(entry);
                if (!match.Success || !recordsByBlob.TryGetValue(match.Groups[1].Value, out var sameBlob))
                {
                    continue;
                }

                foreach (var record in sameBlob)
                {
                    record.SameContentPath ??= match.Groups[2].Value;
                }
            }
        }

        /// <summary>git を実行して標準出力を返す。git が無い・終了コードが 0 以外・タイムアウトの場合は false。</summary>
        private static bool TryRunGit(string workingDirectory, string arguments, string input, int timeoutMilliseconds, out string output)
        {
            output = null;
            try
            {
                using var process = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = "git",
                        Arguments = arguments,
                        WorkingDirectory = workingDirectory,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardInput = input != null,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        StandardOutputEncoding = Encoding.UTF8,
                        StandardErrorEncoding = Encoding.UTF8,
                    },
                };
                process.Start();

                // 出力が多いとパイプが詰まって git が止まるので、読み取りは別スレッドで進める
                var standardOutput = Task.Run(() => process.StandardOutput.ReadToEnd());
                var standardError = Task.Run(() => process.StandardError.ReadToEnd());

                if (input != null)
                {
                    // 日本語のパスを渡すので、コードページに依存しないよう UTF-8 のバイト列を直接書く
                    var bytes = new UTF8Encoding(false).GetBytes(input);
                    process.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
                    process.StandardInput.Close();
                }

                if (!process.WaitForExit(timeoutMilliseconds))
                {
                    process.Kill();
                    return false;
                }

                Task.WaitAll(standardOutput, standardError);
                output = standardOutput.Result;
                return process.ExitCode == 0;
            }
            catch (Exception exception) when (exception is Win32Exception || exception is InvalidOperationException ||
                                              exception is IOException || exception is AggregateException)
            {
                return false;
            }
        }
    }
}
