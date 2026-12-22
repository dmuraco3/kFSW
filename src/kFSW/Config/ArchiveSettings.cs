using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace kFSW.Config
{
    /// <summary>
    /// Persists kFSW user configuration (<c>archivePath</c>, <c>showFlightStrip</c>, <c>terminalOpen</c>)
    /// to <c>GameData/kFSW/PluginData/settings.cfg</c> and resolves <c>.wasm</c> paths against the configured Archive folder.
    /// </summary>
    public static class ArchiveSettings
    {
        private const string RootNodeName = "KFSW_SETTINGS";
        private const string KeyArchivePath = "archivePath";
        private const string KeyTerminalCollapsed = "terminalCollapsed";
        private const string KeyTerminalOpen = "terminalOpen";

        private static bool _loaded;
        private static string _archivePath = string.Empty;
        private static bool _terminalCollapsed;
        private static bool _terminalOpen;

        public static string SettingsFilePath =>
            Path.Combine(KSPUtil.ApplicationRootPath, "GameData", "kFSW", "PluginData", "settings.cfg");

        public static string DefaultArchiveDirectory =>
            Path.Combine(KSPUtil.ApplicationRootPath, "GameData", "kFSW", "FlightSoftware");

        public static bool TerminalCollapsed
        {
            get
            {
                EnsureLoaded();
                return _terminalCollapsed;
            }
            set
            {
                EnsureLoaded();
                if (_terminalCollapsed != value)
                {
                    _terminalCollapsed = value;
                    Save();
                }
            }
        }

        public static bool TerminalOpen
        {
            get
            {
                EnsureLoaded();
                return _terminalOpen;
            }
            set
            {
                EnsureLoaded();
                if (_terminalOpen != value)
                {
                    _terminalOpen = value;
                    Save();
                }
            }
        }

        public static string GetArchiveDirectory()
        {
            EnsureLoaded();
            if (string.IsNullOrWhiteSpace(_archivePath))
            {
                string defaultDir = DefaultArchiveDirectory;
                TryEnsureDirectory(defaultDir);
                return defaultDir;
            }

            return _archivePath;
        }

        public static void ResetArchiveDirectory()
        {
            EnsureLoaded();
            _archivePath = string.Empty;
            TryEnsureDirectory(DefaultArchiveDirectory);
            Save();
        }

        public static bool SetArchiveDirectory(string path, out string error)
        {
            EnsureLoaded();

            if (string.IsNullOrWhiteSpace(path))
            {
                ResetArchiveDirectory();
                error = string.Empty;
                return true;
            }

            string candidate = Unquote(path.Trim());
            if (string.IsNullOrWhiteSpace(candidate))
            {
                ResetArchiveDirectory();
                error = string.Empty;
                return true;
            }

            candidate = Environment.ExpandEnvironmentVariables(candidate);
            if (candidate.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            {
                error = $"Archive path contains invalid characters: '{candidate}'";
                return false;
            }

            if (Path.IsPathRooted(candidate) && !IsFullyRootedPath(candidate))
            {
                error = $"Drive-relative path '{candidate}' is not supported. Use a full path or a path relative to the KSP install folder.";
                return false;
            }

            string fullPath;
            try
            {
                fullPath = IsFullyRootedPath(candidate)
                    ? Path.GetFullPath(candidate)
                    : Path.GetFullPath(Path.Combine(KSPUtil.ApplicationRootPath, candidate));
            }
            catch (Exception ex)
            {
                error = $"Invalid Archive path '{candidate}': {ex.Message}";
                return false;
            }

            if (!Directory.Exists(fullPath))
            {
                error = $"Archive directory does not exist: '{fullPath}'";
                return false;
            }

            _archivePath = fullPath;
            Save();
            error = string.Empty;
            return true;
        }

        public static string[] ListWasmFiles()
        {
            try
            {
                string dir = GetArchiveDirectory();
                if (!Directory.Exists(dir))
                {
                    return Array.Empty<string>();
                }

                string[] paths = Directory.GetFiles(dir, "*.wasm", SearchOption.TopDirectoryOnly);
                List<string> results = new List<string>(paths.Length);
                for (int i = 0; i < paths.Length; i++)
                {
                    string fileName = Path.GetFileName(paths[i]);
                    // Guard against Win32 8.3 wildcard matching (e.g., .wasmx / .wasm_bak).
                    if (fileName.EndsWith(".wasm", StringComparison.OrdinalIgnoreCase))
                    {
                        results.Add(fileName);
                    }
                }

                results.Sort(StringComparer.OrdinalIgnoreCase);
                return results.ToArray();
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[kFSW] Failed to list Archive .wasm files: {ex.Message}");
                return Array.Empty<string>();
            }
        }

        public static bool TryResolveWasmPath(string pathOrName, out string fullPath, out string error)
        {
            fullPath = string.Empty;
            if (string.IsNullOrWhiteSpace(pathOrName))
            {
                error = "Program path is empty.";
                return false;
            }

            string candidate = Unquote(pathOrName.Trim());
            if (string.IsNullOrWhiteSpace(candidate))
            {
                error = "Program path is empty.";
                return false;
            }

            candidate = Environment.ExpandEnvironmentVariables(candidate);
            if (candidate.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            {
                error = $"Program path contains invalid characters: '{candidate}'";
                return false;
            }

            bool isRooted = Path.IsPathRooted(candidate);
            if (isRooted && !IsFullyRootedPath(candidate))
            {
                error = $"Drive-relative program path '{candidate}' is not supported. Use a full path or an Archive-relative name.";
                return false;
            }

            string archiveDir = GetArchiveDirectory();
            try
            {
                string resolved;
                if (isRooted)
                {
                    resolved = Path.GetFullPath(candidate);
                }
                else
                {
                    string archiveFull = EnsureTrailingSeparator(Path.GetFullPath(archiveDir));
                    resolved = Path.GetFullPath(Path.Combine(archiveDir, candidate));
                    StringComparison pathCmp = Path.DirectorySeparatorChar == '\\'
                        ? StringComparison.OrdinalIgnoreCase
                        : StringComparison.Ordinal;

                    if (!resolved.StartsWith(archiveFull, pathCmp))
                    {
                        error = $"Program path '{candidate}' escapes Archive directory '{archiveDir}'.";
                        return false;
                    }
                }

                string withExt = resolved.EndsWith(".wasm", StringComparison.OrdinalIgnoreCase)
                    ? resolved
                    : resolved + ".wasm";

                if (resolved.EndsWith(".wasm", StringComparison.OrdinalIgnoreCase) && File.Exists(resolved))
                {
                    fullPath = resolved;
                    error = string.Empty;
                    return true;
                }

                if (File.Exists(withExt))
                {
                    fullPath = withExt;
                    error = string.Empty;
                    return true;
                }

                if (!resolved.EndsWith(".wasm", StringComparison.OrdinalIgnoreCase) && File.Exists(resolved))
                {
                    error = $"Program file must have a .wasm extension: '{resolved}'";
                    return false;
                }

                error = isRooted
                    ? $"Program file not found: '{withExt}'"
                    : $"Program '{candidate}' not found in Archive '{archiveDir}'.";
                return false;
            }
            catch (Exception ex)
            {
                error = $"Invalid program path '{candidate}': {ex.Message}";
                return false;
            }
        }

        public static void Load()
        {
            _loaded = true;
            _archivePath = string.Empty;
            _terminalCollapsed = false;
            _terminalOpen = false;

            try
            {
                string path = SettingsFilePath;
                if (!File.Exists(path))
                {
                    return;
                }

                ConfigNode? root = ConfigNode.Load(path);
                if (root == null)
                {
                    return;
                }

                ConfigNode node = root.HasNode(RootNodeName) ? root.GetNode(RootNodeName) : root;
                if (node.HasValue(KeyArchivePath))
                {
                    string? rawPath = node.GetValue(KeyArchivePath);
                    string candidate = string.IsNullOrWhiteSpace(rawPath) ? string.Empty : rawPath!.Trim();
                    if (candidate.Length > 0)
                    {
                        string expanded = Environment.ExpandEnvironmentVariables(candidate);
                        if (expanded.IndexOfAny(Path.GetInvalidPathChars()) < 0 &&
                            (!Path.IsPathRooted(expanded) || IsFullyRootedPath(expanded)))
                        {
                            string resolved = IsFullyRootedPath(expanded)
                                ? Path.GetFullPath(expanded)
                                : Path.GetFullPath(Path.Combine(KSPUtil.ApplicationRootPath, expanded));

                            if (Directory.Exists(resolved))
                            {
                                _archivePath = resolved;
                            }
                            else
                            {
                                Debug.LogWarning($"[kFSW] Configured archivePath does not exist ('{resolved}'); falling back to default Archive.");
                                _archivePath = string.Empty;
                            }
                        }
                        else
                        {
                            Debug.LogWarning($"[kFSW] Configured archivePath is invalid ('{candidate}'); falling back to default Archive.");
                            _archivePath = string.Empty;
                        }
                    }
                }

                if (node.HasValue(KeyTerminalCollapsed) && bool.TryParse(node.GetValue(KeyTerminalCollapsed), out bool collapsed))
                {
                    _terminalCollapsed = collapsed;
                }

                if (node.HasValue(KeyTerminalOpen) && bool.TryParse(node.GetValue(KeyTerminalOpen), out bool termOpen))
                {
                    _terminalOpen = termOpen;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[kFSW] Failed to load settings.cfg: {ex.Message}");
            }
        }

        public static void Save()
        {
            string? tmpPath = null;
            try
            {
                string path = SettingsFilePath;
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                ConfigNode node = new ConfigNode(RootNodeName);
                node.AddValue(KeyArchivePath, _archivePath ?? string.Empty);
                node.AddValue(KeyTerminalCollapsed, _terminalCollapsed.ToString());
                node.AddValue(KeyTerminalOpen, _terminalOpen.ToString());

                tmpPath = path + ".tmp";
                node.Save(tmpPath);

                if (File.Exists(path))
                {
                    try
                    {
                        File.Replace(tmpPath, path, null, ignoreMetadataErrors: true);
                    }
                    catch
                    {
                        File.Delete(path);
                        File.Move(tmpPath, path);
                    }
                }
                else
                {
                    File.Move(tmpPath, path);
                }

                tmpPath = null;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[kFSW] Failed to save settings.cfg: {ex.Message}");
                if (!string.IsNullOrEmpty(tmpPath))
                {
                    try
                    {
                        if (File.Exists(tmpPath))
                        {
                            File.Delete(tmpPath);
                        }
                    }
                    catch
                    {
                        // Best-effort temp cleanup.
                    }
                }
            }
        }

        private static bool IsFullyRootedPath(string path)
        {
            if (string.IsNullOrEmpty(path) || !Path.IsPathRooted(path))
            {
                return false;
            }

            if (Path.DirectorySeparatorChar == '\\')
            {
                if (path.Length >= 2 &&
                    (path[0] == '\\' || path[0] == '/') &&
                    (path[1] == '\\' || path[1] == '/'))
                {
                    return true;
                }

                return path.Length >= 3 &&
                    char.IsLetter(path[0]) &&
                    path[1] == ':' &&
                    (path[2] == '\\' || path[2] == '/');
            }

            return true;
        }

        private static string EnsureTrailingSeparator(string fullPath)
        {
            if (fullPath.Length == 0)
            {
                return fullPath;
            }

            char last = fullPath[fullPath.Length - 1];
            if (last == Path.DirectorySeparatorChar || last == Path.AltDirectorySeparatorChar)
            {
                return fullPath;
            }

            return fullPath + Path.DirectorySeparatorChar;
        }

        private static void EnsureLoaded()
        {
            if (!_loaded)
            {
                Load();
            }
        }

        private static void TryEnsureDirectory(string directoryPath)
        {
            try
            {
                if (!string.IsNullOrEmpty(directoryPath) && !Directory.Exists(directoryPath))
                {
                    Directory.CreateDirectory(directoryPath);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[kFSW] Could not create Archive directory '{directoryPath}': {ex.Message}");
            }
        }

        private static string Unquote(string value)
        {
            if (value.Length >= 2 && value[0] == '"' && value[value.Length - 1] == '"')
            {
                return value.Substring(1, value.Length - 2).Trim();
            }

            return value;
        }
    }
}
