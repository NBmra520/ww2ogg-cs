using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace ww2ogg
{
    internal sealed class InputQueue
    {
        public static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

        private readonly List<(string Path, bool IsList)> _sources = new();

        public void Add(string path) => _sources.Add((path, false));

        public void AddList(string listPath) => _sources.Add((listPath, true));

        public (List<string> Files, int Failed, bool IsBatch) Expand(bool recursive, Action<string> reportError)
        {
            var files = new List<string>();
            var seen = new HashSet<string>(PathComparer);
            int failed = 0;
            bool isBatch = _sources.Count > 1;

            void Report(string message)
            {
                reportError(message);
                failed++;
            }

            void AddFile(string fullPath, string displayPath)
            {
                if (seen.Add(fullPath)) files.Add(displayPath);
            }

            void ExpandPath(string path, string listDirectory = null, string context = null)
            {
                try
                {
                    string fullPath = listDirectory == null
                        ? Path.GetFullPath(path)
                        : Path.GetFullPath(path, listDirectory);
                    if (Directory.Exists(fullPath))
                    {
                        isBatch = true;
                        foreach (string file in FindAudioFiles(fullPath, recursive, Report))
                        {
                            AddFile(file, file);
                        }
                    }
                    else
                    {
                        AddFile(fullPath, listDirectory == null ? path : fullPath);
                    }
                }
                catch (Exception error) when (IsPathError(error))
                {
                    Report($"{context ?? path}: {error.Message}");
                }
            }

            foreach (var (path, isList) in _sources)
            {
                if (!isList)
                {
                    ExpandPath(path);
                    continue;
                }

                isBatch = true;
                try
                {
                    string fullPath = Path.GetFullPath(path);
                    string directory = Path.GetDirectoryName(fullPath);
                    int lineNumber = 0;
                    bool hasEntries = false;
                    foreach (string line in File.ReadLines(fullPath, new UTF8Encoding(false, true)))
                    {
                        lineNumber++;
                        string entry = line.Trim();
                        if (entry.Length == 0 || entry[0] == '#') continue;

                        hasEntries = true;
                        string context = $"{path}:{lineNumber}";
                        if (entry[0] == '"' || entry[^1] == '"')
                        {
                            if (entry.Length < 2 || entry[0] != '"' || entry[^1] != '"')
                            {
                                Report($"{context}: unmatched quotes in input path");
                                continue;
                            }
                            entry = entry[1..^1];
                        }
                        if (string.IsNullOrWhiteSpace(entry))
                        {
                            Report($"{context}: empty input path");
                            continue;
                        }
                        ExpandPath(entry, directory, context);
                    }
                    if (!hasEntries) Report($"{path}: no input paths in queue");
                }
                catch (Exception error) when (IsPathError(error))
                {
                    Report($"{path}: {error.Message}");
                }
            }

            return (files, failed, isBatch);
        }

        private static List<string> FindAudioFiles(string directory, bool recursive, Action<string> reportError)
        {
            var pending = new Stack<string>();
            var files = new List<string>();
            bool readFailure = false;
            pending.Push(directory);
            while (pending.TryPop(out string current))
            {
                try
                {
                    foreach (FileSystemInfo item in new DirectoryInfo(current).EnumerateFileSystemInfos())
                    {
                        FileAttributes attributes = item.Attributes;
                        if ((attributes & FileAttributes.Directory) != 0)
                        {
                            if (recursive && (attributes & FileAttributes.ReparsePoint) == 0)
                                pending.Push(item.FullName);
                        }
                        else if (IsAudioInput(item.Extension))
                        {
                            files.Add(item.FullName);
                        }
                    }
                }
                catch (Exception error) when (IsPathError(error))
                {
                    readFailure = true;
                    reportError($"{current}: {error.Message}");
                }
            }

            if (files.Count == 0 && !readFailure)
                reportError($"{directory}: no WEM, PCK or BNK inputs found");

            files.Sort(StringComparer.Ordinal);
            return files;
        }

        private static bool IsAudioInput(string extension) =>
            extension.Equals(".wem", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".pck", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".bnk", StringComparison.OrdinalIgnoreCase);

        private static bool IsPathError(Exception error) =>
            error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;
    }
}
