using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using ShortcutFinder.Interop;
using ShortcutFinder.Models;

namespace ShortcutFinder.Services;

public sealed class ShortcutService
{
    private static readonly HashSet<string> SystemSkipTopFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "$RECYCLE.BIN",
        "System Volume Information",
        "Windows",
        "ProgramData",
        "Recovery",
        "PerfLogs",
        "$WinREAgent",
        "Config.Msi",
        "MSOCache",
        "Documents and Settings"
    };

    private static readonly HashSet<string> GenericExecutableNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "setup.exe",
        "install.exe",
        "uninstall.exe",
        "unins000.exe",
        "launcher.exe",
        "update.exe",
        "updater.exe"
    };

    private readonly Stack<UndoBatch> _undoStack = new();

    public bool CanUndo => _undoStack.Count > 0;

    public string? NextUndoDescription => _undoStack.Count > 0 ? _undoStack.Peek().Description : null;

    public void ClearUndoHistory() => _undoStack.Clear();

    public Task<ScanSummary> ScanFolderAsync(
        string rootFolder,
        bool includeSubfolders,
        bool includeBrokenWorkingDir,
        IProgress<(int scanned, int broken, string currentFile)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var tcs = new TaskCompletionSource<ScanSummary>(TaskCreationOptions.RunContinuationsAsynchronously);

        var staThread = new Thread(() =>
        {
            try
            {
                var sw = Stopwatch.StartNew();
                var brokenList = new List<ShortcutItem>();
                var unreachableUncRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                var readyDriveRoots = DriveInfo.GetDrives()
                    .Where(SafeIsDriveReady)
                    .Select(d => d.Name) // e.g. "C:\", "D:\", "E:\"
                    .ToList();

                var mountedDrives = readyDriveRoots
                    .Select(r => r.TrimEnd('\\'))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var enumOptions = new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    RecurseSubdirectories = includeSubfolders,
                    ReturnSpecialDirectories = false,
                    AttributesToSkip = FileAttributes.ReparsePoint
                };

                int totalScanned = 0;
                int skippedSpecial = 0;

                foreach (string lnkPath in Directory.EnumerateFiles(rootFolder, "*.lnk", enumOptions))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    totalScanned++;

                    if (totalScanned % 15 == 0 || totalScanned == 1)
                    {
                        progress?.Report((totalScanned, brokenList.Count, Path.GetFileName(lnkPath)));
                    }

                    var inspection = InspectShortcut(lnkPath, includeBrokenWorkingDir, mountedDrives, unreachableUncRoots);
                    if (inspection.IsSpecialOrSkipped)
                    {
                        skippedSpecial++;
                        continue;
                    }

                    if (inspection.BrokenItem is not null)
                    {
                        brokenList.Add(inspection.BrokenItem);
                    }
                }

                // Automatically predict moved targets across all mounted drives & shifted top-level folders!
                var (predictedCount, topMigrationHint) = PredictMovedTargetsAcrossRoots(brokenList, readyDriveRoots);

                sw.Stop();
                progress?.Report((totalScanned, brokenList.Count, string.Empty));
                tcs.TrySetResult(new ScanSummary(
                    totalScanned,
                    brokenList,
                    predictedCount,
                    topMigrationHint,
                    skippedSpecial,
                    sw.Elapsed));
            }
            catch (OperationCanceledException oce)
            {
                tcs.TrySetCanceled(oce.CancellationToken);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        staThread.IsBackground = true;
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();

        return tcs.Task;
    }

    /// <summary>
    /// Smart cross-drive &amp; shifted-folder target predictor.
    /// For example, if a shortcut points to "F:\Games\Hades\Hades.exe" (or "F:\OldWrapper\Games\Hades\Hades.exe")
    /// and F:\ is gone or the folder moved to E:\, automatically checks all available drives ("E:\Games\Hades\Hades.exe",
    /// "E:\Archive\Games\Hades\Hades.exe", etc.) without slow full-disk crawling, using batch drive consensus to break ties.
    /// </summary>
    public static (int PredictedCount, string? TopMigrationHint) PredictMovedTargetsAcrossRoots(
        IReadOnlyList<ShortcutItem> brokenItems,
        IReadOnlyList<string>? candidateRoots = null)
    {
        if (brokenItems.Count == 0)
            return (0, null);

        var roots = (candidateRoots ?? DriveInfo.GetDrives().Where(SafeIsDriveReady).Select(d => d.Name).ToList())
            .Where(r => !string.IsNullOrWhiteSpace(r) && Directory.Exists(r))
            .Select(NormalizeTrailingSlash)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (roots.Count == 0)
            return (0, null);

        string systemDrive = NormalizeTrailingSlash(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\");
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string currentUserName = Path.GetFileName(userProfile.TrimEnd('\\', '/'));

        // Cache 1st-level directories of each mounted root once (takes < 3ms total)
        var topSubdirsByRoot = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var topEnum = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
        };

        foreach (string root in roots)
        {
            var subdirs = new List<string>();
            try
            {
                foreach (string dir in Directory.EnumerateDirectories(root, "*", topEnum))
                {
                    string name = Path.GetFileName(dir);
                    if (!SystemSkipTopFolders.Contains(name))
                    {
                        subdirs.Add(dir);
                    }
                }
            }
            catch
            {
                // Ignore inaccessible roots
            }
            topSubdirsByRoot[root] = subdirs;
        }

        // First pass: gather candidate matches per item with tier score
        var perItemCandidates = new List<(ShortcutItem Item, string OldRoot, List<(string CandidatePath, string DestRoot, int Tier, string Note)> Candidates)>();
        var rootConsensus = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in brokenItems)
        {
            if (item.IsFixed ||
                item.IssueKind == ShortcutIssueKind.MissingWorkingDirectory ||
                string.IsNullOrWhiteSpace(item.TargetPath))
            {
                continue;
            }

            string expandedTarget = Environment.ExpandEnvironmentVariables(item.TargetPath);
            if (!TrySplitRootAndRelative(expandedTarget, out string oldRoot, out string relativePath))
                continue;

            bool expectFolder = item.TargetLooksLikeFolder;
            var candidates = FindSmartCandidatesForTarget(
                oldRoot,
                relativePath,
                expectFolder,
                roots,
                topSubdirsByRoot,
                userProfile,
                currentUserName);

            if (candidates.Count > 0)
            {
                int bestTier = candidates.Min(c => c.Tier);
                var bestTierCandidates = candidates.Where(c => c.Tier == bestTier).ToList();

                foreach (var destRoot in bestTierCandidates.Select(c => c.DestRoot).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    rootConsensus[destRoot] = rootConsensus.GetValueOrDefault(destRoot) + 1;
                }

                perItemCandidates.Add((item, oldRoot, bestTierCandidates));
            }
        }

        // Second pass: pick winning candidate using batch drive consensus (and non-OS drive preference on ties)
        int predictedCount = 0;
        var migrationCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var (item, oldRoot, candidates) in perItemCandidates)
        {
            var winner = candidates
                .OrderByDescending(c => rootConsensus.GetValueOrDefault(c.DestRoot))
                .ThenByDescending(c => !string.Equals(c.DestRoot, systemDrive, StringComparison.OrdinalIgnoreCase))
                .First();

            item.ProposedTargetPath = winner.CandidatePath;
            item.PredictionNote = winner.Note;
            item.IsAutoPredicted = true;
            item.StatusText = $"{item.StatusText} · {winner.Note}";
            predictedCount++;

            string migrationKey = $"{FormatRootDisplay(oldRoot)} ➜ {FormatRootDisplay(winner.DestRoot)}";
            migrationCounts[migrationKey] = migrationCounts.GetValueOrDefault(migrationKey) + 1;
        }

        string? topMigrationHint = migrationCounts.Count > 0
            ? migrationCounts.OrderByDescending(kv => kv.Value).First().Key
            : null;

        return (predictedCount, topMigrationHint);
    }

    private static List<(string CandidatePath, string DestRoot, int Tier, string Note)> FindSmartCandidatesForTarget(
        string oldRoot,
        string relativePath,
        bool expectFolder,
        List<string> roots,
        Dictionary<string, List<string>> topSubdirsByRoot,
        string userProfile,
        string currentUserName)
    {
        var results = new List<(string CandidatePath, string DestRoot, int Tier, string Note)>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddCandidate(string candidatePath, string destRoot, int tier, string note)
        {
            if (!seenPaths.Add(candidatePath))
                return;

            bool exists = expectFolder
                ? (Directory.Exists(candidatePath) || File.Exists(candidatePath))
                : (File.Exists(candidatePath) || Directory.Exists(candidatePath));

            if (exists)
            {
                results.Add((candidatePath, destRoot, tier, note));
            }
        }

        // TIER 1: Exact same folder structure on another drive (e.g. F:\Games\Hades\Hades.exe -> E:\Games\Hades\Hades.exe)
        foreach (string root in roots)
        {
            if (string.Equals(root, oldRoot, StringComparison.OrdinalIgnoreCase))
                continue;

            string candidate = Path.Combine(root, relativePath);
            TryAddCandidate(candidate, root, tier: 1, note: $"{FormatRootDisplay(root)} sürücüsünde bulundu ✨");
        }

        if (results.Count > 0)
            return results;

        // TIER 2: Program Files <-> Program Files (x86) OR Users\<OldUser>\... across drives & current profile
        const string pf64 = @"Program Files\";
        const string pf86 = @"Program Files (x86)\";
        if (relativePath.StartsWith(pf64, StringComparison.OrdinalIgnoreCase) ||
            relativePath.StartsWith(pf86, StringComparison.OrdinalIgnoreCase))
        {
            string swappedRelative = relativePath.StartsWith(pf64, StringComparison.OrdinalIgnoreCase)
                ? string.Concat(pf86, relativePath.AsSpan(pf64.Length))
                : string.Concat(pf64, relativePath.AsSpan(pf86.Length));

            foreach (string root in roots)
            {
                TryAddCandidate(Path.Combine(root, swappedRelative), root, tier: 2, note: $"{FormatRootDisplay(root)} Program Files altında bulundu ✨");
            }
        }

        if (relativePath.StartsWith(@"Users\", StringComparison.OrdinalIgnoreCase))
        {
            string[] segs = relativePath.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length >= 3)
            {
                string afterUserName = string.Join('\\', segs.Skip(2));
                if (!string.IsNullOrWhiteSpace(userProfile))
                {
                    string profileRoot = NormalizeTrailingSlash(Path.GetPathRoot(userProfile) ?? @"C:\");
                    TryAddCandidate(Path.Combine(userProfile, afterUserName), profileRoot, tier: 2, note: "Mevcut kullanıcı klasöründe bulundu ✨");
                }

                foreach (string root in roots)
                {
                    if (!string.IsNullOrWhiteSpace(currentUserName))
                    {
                        TryAddCandidate(Path.Combine(root, "Users", currentUserName, afterUserName), root, tier: 2, note: $"{FormatRootDisplay(root)} kullanıcı klasöründe bulundu ✨");
                    }
                    TryAddCandidate(Path.Combine(root, afterUserName), root, tier: 2, note: $"{FormatRootDisplay(root)} sürücüsünde bulundu ✨");
                }
            }
        }

        if (results.Count > 0)
            return results;

        // TIER 3: Wrapped inside a 1st-level root directory on any drive
        // e.g. F:\Games\Hades\Hades.exe -> E:\OldFDrive\Games\Hades\Hades.exe or E:\Archive\Games\Hades\Hades.exe
        foreach (string root in roots)
        {
            if (!topSubdirsByRoot.TryGetValue(root, out var topDirs))
                continue;

            foreach (string topDir in topDirs)
            {
                string candidate = Path.Combine(topDir, relativePath);
                TryAddCandidate(candidate, root, tier: 3, note: $"{topDir}\\ altında bulundu ✨");
            }
        }

        if (results.Count > 0)
            return results;

        // TIER 4: Unwrapped 1 folder level up (e.g. F:\Archive\Games\Hades\Hades.exe -> E:\Games\Hades\Hades.exe)
        string[] relParts = relativePath.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (relParts.Length >= 2)
        {
            string leafName = relParts[^1];
            bool safeToStripOneLevel = relParts.Length >= 3 ||
                                       (expectFolder && relParts.Length >= 2) ||
                                       !GenericExecutableNames.Contains(leafName);

            // Require at least parentFolder\target OR folder shortcut so we don't blindly match bare files at C:\file.exe unless structured
            if (safeToStripOneLevel && (relParts.Length >= 3 || expectFolder))
            {
                string strippedRelative = string.Join('\\', relParts.Skip(1));
                foreach (string root in roots)
                {
                    TryAddCandidate(Path.Combine(root, strippedRelative), root, tier: 4, note: $"{FormatRootDisplay(root)} sürücüsünde bulundu ✨");
                }

                if (results.Count == 0)
                {
                    foreach (string root in roots)
                    {
                        if (!topSubdirsByRoot.TryGetValue(root, out var topDirs))
                            continue;

                        foreach (string topDir in topDirs)
                        {
                            TryAddCandidate(Path.Combine(topDir, strippedRelative), root, tier: 4, note: $"{topDir}\\ altında bulundu ✨");
                        }
                    }
                }
            }
        }

        return results;
    }

    private static bool TrySplitRootAndRelative(string fullPath, out string rootPrefix, out string relativePath)
    {
        rootPrefix = string.Empty;
        relativePath = string.Empty;

        if (string.IsNullOrWhiteSpace(fullPath))
            return false;

        // Drive letter path: "F:\Folder\App.exe"
        if (fullPath.Length >= 3 &&
            char.IsLetter(fullPath[0]) &&
            fullPath[1] == ':' &&
            (fullPath[2] == '\\' || fullPath[2] == '/'))
        {
            rootPrefix = fullPath[..2] + "\\";
            relativePath = fullPath[3..].TrimStart('\\', '/');
            return !string.IsNullOrWhiteSpace(relativePath);
        }

        // UNC path: "\\Server\Share\Folder\App.exe"
        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            string trimmed = fullPath.TrimStart('\\');
            string[] parts = trimmed.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 3)
            {
                rootPrefix = $@"\\{parts[0]}\{parts[1]}\";
                relativePath = string.Join('\\', parts.Skip(2));
                return !string.IsNullOrWhiteSpace(relativePath);
            }
        }

        return false;
    }

    private static string NormalizeTrailingSlash(string path) =>
        path.EndsWith('\\') ? path : path + "\\";

    private static string FormatRootDisplay(string root)
    {
        // For standard drive root "E:\" -> "E:\", for folder root "C:\Temp\DiskE\" -> "DiskE"
        if (root.Length == 3 && char.IsLetter(root[0]) && root[1] == ':')
            return root;

        string trimmed = root.TrimEnd('\\', '/');
        string name = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? root : name + "\\";
    }

    private static bool SafeIsDriveReady(DriveInfo drive)
    {
        try
        {
            return drive.IsReady;
        }
        catch
        {
            return false;
        }
    }

    private static (ShortcutItem? BrokenItem, bool IsSpecialOrSkipped) InspectShortcut(
        string lnkPath,
        bool includeBrokenWorkingDir,
        HashSet<string> mountedDrives,
        HashSet<string> unreachableUncRoots)
    {
        object? comObj = null;
        try
        {
            comObj = new ShellLinkInterop.ShellLinkCoClass();
            var shellLink = (ShellLinkInterop.IShellLinkW)comObj;
            var persistFile = (IPersistFile)comObj;

            persistFile.Load(lnkPath, ShellLinkInterop.STGM_READ);

            var sbTarget = new StringBuilder(1024);
            shellLink.GetPath(sbTarget, sbTarget.Capacity, IntPtr.Zero, 0);
            string resolvedTarget = sbTarget.ToString().Trim();

            var sbRaw = new StringBuilder(1024);
            shellLink.GetPath(sbRaw, sbRaw.Capacity, IntPtr.Zero, ShellLinkInterop.SLGP_RAWPATH);
            string rawTarget = sbRaw.ToString().Trim();

            string effectiveTarget = !string.IsNullOrWhiteSpace(resolvedTarget) ? resolvedTarget : rawTarget;

            // Virtual / Shell Namespace / UWP / PIDL-only shortcut
            if (string.IsNullOrWhiteSpace(effectiveTarget) ||
                effectiveTarget.StartsWith("::", StringComparison.Ordinal) ||
                effectiveTarget.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
            {
                return (null, true);
            }

            // MSI Advertised shortcut check (e.g. Microsoft Office or Windows Installer managed shortcuts)
            if (ShellLinkInterop.IsValidMsiAdvertisedShortcut(lnkPath))
            {
                return (null, true);
            }

            var sbWorkDir = new StringBuilder(1024);
            shellLink.GetWorkingDirectory(sbWorkDir, sbWorkDir.Capacity);
            string workingDir = sbWorkDir.ToString().Trim();

            var sbArgs = new StringBuilder(2048);
            shellLink.GetArguments(sbArgs, sbArgs.Capacity);
            string arguments = sbArgs.ToString();

            var sbDesc = new StringBuilder(1024);
            shellLink.GetDescription(sbDesc, sbDesc.Capacity);
            string description = sbDesc.ToString();

            var sbIcon = new StringBuilder(1024);
            shellLink.GetIconLocation(sbIcon, sbIcon.Capacity, out int iconIndex);
            string iconLocation = sbIcon.ToString().Trim();

            string expandedTarget = Environment.ExpandEnvironmentVariables(effectiveTarget);
            string expandedRaw = !string.IsNullOrWhiteSpace(rawTarget)
                ? Environment.ExpandEnvironmentVariables(rawTarget)
                : expandedTarget;

            var targetStatus = CheckPathStatus(expandedTarget, expandedRaw, mountedDrives, unreachableUncRoots);
            if (!targetStatus.Exists)
            {
                return (new ShortcutItem
                {
                    ShortcutPath = lnkPath,
                    TargetPath = effectiveTarget,
                    RawTargetPath = rawTarget,
                    WorkingDirectory = workingDir,
                    Arguments = arguments,
                    Description = description,
                    IconLocation = iconLocation,
                    IconIndex = iconIndex,
                    IssueKind = targetStatus.IssueKind,
                    StatusText = targetStatus.StatusMessage,
                    IsSelected = true
                }, false);
            }

            if (includeBrokenWorkingDir && !string.IsNullOrWhiteSpace(workingDir))
            {
                string expandedWorkDir = Environment.ExpandEnvironmentVariables(workingDir);
                if (!Directory.Exists(expandedWorkDir))
                {
                    string? parentDir = Path.GetDirectoryName(expandedTarget);
                    return (new ShortcutItem
                    {
                        ShortcutPath = lnkPath,
                        TargetPath = effectiveTarget,
                        RawTargetPath = rawTarget,
                        WorkingDirectory = workingDir,
                        Arguments = arguments,
                        Description = description,
                        IconLocation = iconLocation,
                        IconIndex = iconIndex,
                        IssueKind = ShortcutIssueKind.MissingWorkingDirectory,
                        StatusText = $"Başlama klasörü yok: {workingDir}",
                        ProposedTargetPath = parentDir is not null && Directory.Exists(parentDir) ? effectiveTarget : string.Empty,
                        IsSelected = true
                    }, false);
                }
            }

            return (null, false);
        }
        catch
        {
            return (null, true);
        }
        finally
        {
            if (comObj is not null && Marshal.IsComObject(comObj))
            {
                Marshal.FinalReleaseComObject(comObj);
            }
        }
    }

    private static (bool Exists, ShortcutIssueKind IssueKind, string StatusMessage) CheckPathStatus(
        string expandedTarget,
        string expandedRaw,
        HashSet<string> mountedDrives,
        HashSet<string> unreachableUncRoots)
    {
        // 1. UNC network path check with short timeout & share caching
        if (expandedTarget.StartsWith(@"\\", StringComparison.Ordinal))
        {
            string uncRoot = GetUncShareRoot(expandedTarget);
            if (unreachableUncRoots.Contains(uncRoot))
            {
                return (false, ShortcutIssueKind.UnreachableNetwork, $"Ağ paylaşımına erişilemiyor ({uncRoot})");
            }

            bool uncExists = CheckUncExistsWithTimeout(expandedTarget, TimeSpan.FromMilliseconds(1500), out bool timedOut);
            if (uncExists)
                return (true, ShortcutIssueKind.Fixed, "Geçerli");

            if (timedOut)
            {
                unreachableUncRoots.Add(uncRoot);
                return (false, ShortcutIssueKind.UnreachableNetwork, $"Ağ yolu zaman aşımına uğradı ({uncRoot})");
            }

            bool rootReachable = CheckUncExistsWithTimeout(uncRoot, TimeSpan.FromMilliseconds(1000), out bool rootTimedOut);
            if (!rootReachable || rootTimedOut)
            {
                unreachableUncRoots.Add(uncRoot);
                return (false, ShortcutIssueKind.UnreachableNetwork, $"Ağ paylaşımına erişilemiyor ({uncRoot})");
            }

            return (false, ShortcutIssueKind.MissingTarget, "Ağ üzerindeki hedef bulunamadı");
        }

        // 2. Local drive availability check (e.g. "F:")
        if (expandedTarget.Length >= 2 && char.IsLetter(expandedTarget[0]) && expandedTarget[1] == ':')
        {
            string drivePrefix = expandedTarget[..2];
            if (!mountedDrives.Contains(drivePrefix))
            {
                if (!string.Equals(expandedRaw, expandedTarget, StringComparison.OrdinalIgnoreCase) &&
                    (File.Exists(expandedRaw) || Directory.Exists(expandedRaw)))
                {
                    return (true, ShortcutIssueKind.Fixed, "Geçerli");
                }

                return (false, ShortcutIssueKind.MissingDrive, $"Sürücü yok ({drivePrefix}\\)");
            }
        }

        // 3. Direct File or Directory existence check
        if (File.Exists(expandedTarget) || Directory.Exists(expandedTarget))
            return (true, ShortcutIssueKind.Fixed, "Geçerli");

        if (!string.Equals(expandedRaw, expandedTarget, StringComparison.OrdinalIgnoreCase) &&
            (File.Exists(expandedRaw) || Directory.Exists(expandedRaw)))
        {
            return (true, ShortcutIssueKind.Fixed, "Geçerli");
        }

        const string x86Prefix = @"C:\Program Files (x86)\";
        const string x64Prefix = @"C:\Program Files\";
        if (expandedTarget.StartsWith(x86Prefix, StringComparison.OrdinalIgnoreCase))
        {
            string alt64 = string.Concat(x64Prefix, expandedTarget.AsSpan(x86Prefix.Length));
            if (File.Exists(alt64) || Directory.Exists(alt64))
                return (true, ShortcutIssueKind.Fixed, "Geçerli");
        }

        return (false, ShortcutIssueKind.MissingTarget, "Hedef bulunamadı");
    }

    private static string GetUncShareRoot(string uncPath)
    {
        string trimmed = uncPath.TrimStart('\\');
        string[] parts = trimmed.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
            return $@"\\{parts[0]}\{parts[1]}";
        return uncPath;
    }

    private static bool CheckUncExistsWithTimeout(string path, TimeSpan timeout, out bool timedOut)
    {
        timedOut = false;
        var task = Task.Run(() => File.Exists(path) || Directory.Exists(path));
        if (task.Wait(timeout))
        {
            return task.Result;
        }

        timedOut = true;
        return false;
    }

    /// <summary>
    /// Fixes a single shortcut item and records an undo entry.
    /// </summary>
    public bool FixShortcut(
        ShortcutItem item,
        string newTargetPath,
        out string? errorMessage,
        string? newWorkingDirectory = null,
        string? newArguments = null,
        bool recordUndo = true)
    {
        var entries = new List<(string, byte[], string, string, ShortcutIssueKind, string)>();
        bool ok = FixShortcutCore(item, newTargetPath, newWorkingDirectory, newArguments, entries, out errorMessage);
        if (ok && recordUndo && entries.Count > 0)
        {
            _undoStack.Push(new UndoBatch($"'{item.ShortcutName}' onarımı", entries));
        }

        return ok;
    }

    /// <summary>
    /// Applies proposed targets across multiple shortcuts as a single undoable batch.
    /// </summary>
    public (int FixedCount, int FailedCount, string? LastError) ApplyBatchFixes(
        IEnumerable<(ShortcutItem Item, string NewTargetPath)> fixes,
        string batchDescription)
    {
        var undoEntries = new List<(string, byte[], string, string, ShortcutIssueKind, string)>();
        int fixedCount = 0;
        int failedCount = 0;
        string? lastError = null;

        foreach (var (item, newTarget) in fixes)
        {
            if (FixShortcutCore(item, newTarget, null, null, undoEntries, out string? err))
            {
                fixedCount++;
            }
            else
            {
                failedCount++;
                lastError = err;
            }
        }

        if (undoEntries.Count > 0)
        {
            _undoStack.Push(new UndoBatch($"{batchDescription} ({undoEntries.Count} kısayol)", undoEntries));
        }

        return (fixedCount, failedCount, lastError);
    }

    private static bool FixShortcutCore(
        ShortcutItem item,
        string newTargetPath,
        string? explicitWorkingDirectory,
        string? explicitArguments,
        List<(string, byte[], string, string, ShortcutIssueKind, string)> undoEntries,
        out string? errorMessage)
    {
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(newTargetPath))
        {
            errorMessage = "Yeni hedef yol boş olamaz.";
            return false;
        }

        newTargetPath = newTargetPath.Trim().Trim('"');
        string expandedNewTarget = Environment.ExpandEnvironmentVariables(newTargetPath);

        bool isFile = File.Exists(expandedNewTarget);
        bool isDir = !isFile && Directory.Exists(expandedNewTarget);
        if (!isFile && !isDir)
        {
            errorMessage = $"Belirtilen yeni hedef bulunamadı:\n{newTargetPath}";
            return false;
        }

        if (!File.Exists(item.ShortcutPath))
        {
            errorMessage = $"Kısayol dosyası artık mevcut değil:\n{item.ShortcutPath}";
            return false;
        }

        object? comObj = null;
        try
        {
            byte[] originalBytes = File.ReadAllBytes(item.ShortcutPath);
            string oldTarget = item.TargetPath;
            string oldWorkDir = item.WorkingDirectory;
            var oldIssue = item.IssueKind;
            string oldStatus = item.StatusText;

            var attrs = File.GetAttributes(item.ShortcutPath);
            if ((attrs & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(item.ShortcutPath, attrs & ~FileAttributes.ReadOnly);
            }

            comObj = new ShellLinkInterop.ShellLinkCoClass();
            var shellLink = (ShellLinkInterop.IShellLinkW)comObj;
            var persistFile = (IPersistFile)comObj;

            persistFile.Load(item.ShortcutPath, ShellLinkInterop.STGM_READWRITE);

            int hr = shellLink.SetPath(newTargetPath);
            if (hr < 0)
            {
                Marshal.ThrowExceptionForHR(hr);
            }

            string updatedWorkDir = explicitWorkingDirectory is not null
                ? explicitWorkingDirectory.Trim()
                : ComputeUpdatedWorkingDirectory(oldTarget, oldWorkDir, expandedNewTarget, isDir);

            shellLink.SetWorkingDirectory(updatedWorkDir);

            if (explicitArguments is not null)
            {
                shellLink.SetArguments(explicitArguments);
            }

            if (!string.IsNullOrWhiteSpace(item.IconLocation))
            {
                string updatedIcon = ComputeUpdatedIconLocation(oldTarget, item.IconLocation, expandedNewTarget);
                if (!string.Equals(updatedIcon, item.IconLocation, StringComparison.OrdinalIgnoreCase))
                {
                    shellLink.SetIconLocation(updatedIcon, item.IconIndex);
                    item.IconLocation = updatedIcon;
                }
            }

            persistFile.Save(item.ShortcutPath, true);

            undoEntries.Add((item.ShortcutPath, originalBytes, oldTarget, oldWorkDir, oldIssue, oldStatus));

            item.TargetPath = newTargetPath;
            item.RawTargetPath = newTargetPath;
            item.WorkingDirectory = updatedWorkDir;
            if (explicitArguments is not null)
            {
                item.Arguments = explicitArguments;
            }
            item.ProposedTargetPath = string.Empty;
            item.PredictionNote = string.Empty;
            item.IsAutoPredicted = false;
            item.IssueKind = ShortcutIssueKind.Fixed;
            item.StatusText = "Onarıldı ✓";
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            errorMessage = $"'{item.ShortcutFileName}' yazma korumalı veya yönetici izni gerektiriyor.";
            return false;
        }
        catch (Exception ex)
        {
            errorMessage = $"'{item.ShortcutFileName}' kaydedilemedi: {ex.Message}";
            return false;
        }
        finally
        {
            if (comObj is not null && Marshal.IsComObject(comObj))
            {
                Marshal.FinalReleaseComObject(comObj);
            }
        }
    }

    private static string ComputeUpdatedWorkingDirectory(
        string oldTarget,
        string oldWorkingDir,
        string expandedNewTarget,
        bool newTargetIsDirectory)
    {
        string defaultNewWorkDir = newTargetIsDirectory
            ? expandedNewTarget
            : (Path.GetDirectoryName(expandedNewTarget) ?? string.Empty);

        if (string.IsNullOrWhiteSpace(oldWorkingDir))
            return defaultNewWorkDir;

        string? oldTargetDir = string.IsNullOrWhiteSpace(oldTarget) ? null : Path.GetDirectoryName(oldTarget);
        if (oldTargetDir is not null &&
            string.Equals(
                oldWorkingDir.TrimEnd('\\', '/'),
                oldTargetDir.TrimEnd('\\', '/'),
                StringComparison.OrdinalIgnoreCase))
        {
            return defaultNewWorkDir;
        }

        string expandedOldWorkDir = Environment.ExpandEnvironmentVariables(oldWorkingDir);
        if (!Directory.Exists(expandedOldWorkDir))
            return defaultNewWorkDir;

        return oldWorkingDir;
    }

    private static string ComputeUpdatedIconLocation(string oldTarget, string oldIconLocation, string expandedNewTarget)
    {
        if (string.Equals(oldIconLocation, oldTarget, StringComparison.OrdinalIgnoreCase))
            return expandedNewTarget;

        string expandedIcon = Environment.ExpandEnvironmentVariables(oldIconLocation);
        if (File.Exists(expandedIcon))
            return oldIconLocation;

        if (TryDetectPrefixShift(oldTarget, expandedNewTarget, out string oldPrefix, out string newPrefix) &&
            oldIconLocation.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase))
        {
            string candidateIcon = string.Concat(newPrefix, oldIconLocation.AsSpan(oldPrefix.Length));
            if (File.Exists(Environment.ExpandEnvironmentVariables(candidateIcon)))
                return candidateIcon;
        }

        return oldIconLocation;
    }

    /// <summary>
    /// Restores the last modified batch of shortcuts byte-for-byte.
    /// </summary>
    public (int RestoredCount, string Description, string? ErrorMessage) UndoLastBatch(IEnumerable<ShortcutItem> currentItems)
    {
        if (_undoStack.Count == 0)
            return (0, string.Empty, "Geri alınacak işlem yok.");

        var batch = _undoStack.Pop();
        var itemMap = currentItems.ToDictionary(i => i.ShortcutPath, StringComparer.OrdinalIgnoreCase);
        int restored = 0;
        string? lastError = null;

        foreach (var entry in batch.Entries)
        {
            try
            {
                File.WriteAllBytes(entry.ShortcutPath, entry.OriginalBytes);
                if (itemMap.TryGetValue(entry.ShortcutPath, out var item))
                {
                    item.TargetPath = entry.OldTarget;
                    item.WorkingDirectory = entry.OldWorkingDir;
                    item.IssueKind = entry.OldIssue;
                    item.StatusText = entry.OldStatus;
                }
                restored++;
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
            }
        }

        return (restored, batch.Description, lastError);
    }

    public static List<(ShortcutItem Item, string SuggestedTarget)> FindSiblingMatchesFromPrefixShift(
        string oldTarget,
        string newTarget,
        IEnumerable<ShortcutItem> otherBrokenItems,
        out string detectedOldPrefix,
        out string detectedNewPrefix)
    {
        var matches = new List<(ShortcutItem, string)>();
        if (!TryDetectPrefixShift(oldTarget, newTarget, out detectedOldPrefix, out detectedNewPrefix))
            return matches;

        foreach (var item in otherBrokenItems)
        {
            if (item.IsFixed || string.IsNullOrWhiteSpace(item.TargetPath))
                continue;

            if (item.TargetPath.StartsWith(detectedOldPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string candidate = string.Concat(detectedNewPrefix, item.TargetPath.AsSpan(detectedOldPrefix.Length));
                string expanded = Environment.ExpandEnvironmentVariables(candidate);
                if (File.Exists(expanded) || Directory.Exists(expanded))
                {
                    matches.Add((item, candidate));
                }
            }
        }

        return matches;
    }

    public static bool TryDetectPrefixShift(
        string oldPath,
        string newPath,
        out string oldPrefix,
        out string newPrefix)
    {
        oldPrefix = string.Empty;
        newPrefix = string.Empty;

        if (string.IsNullOrWhiteSpace(oldPath) || string.IsNullOrWhiteSpace(newPath))
            return false;

        string[] oldParts = oldPath.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        string[] newParts = newPath.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);

        int commonSuffixCount = 0;
        while (commonSuffixCount < oldParts.Length &&
               commonSuffixCount < newParts.Length &&
               string.Equals(
                   oldParts[oldParts.Length - 1 - commonSuffixCount],
                   newParts[newParts.Length - 1 - commonSuffixCount],
                   StringComparison.OrdinalIgnoreCase))
        {
            commonSuffixCount++;
        }

        if (commonSuffixCount == 0)
            return false;

        int oldPrefixParts = oldParts.Length - commonSuffixCount;
        int newPrefixParts = newParts.Length - commonSuffixCount;
        if (oldPrefixParts <= 0 || newPrefixParts <= 0)
            return false;

        bool oldUnc = oldPath.StartsWith(@"\\", StringComparison.Ordinal);
        bool newUnc = newPath.StartsWith(@"\\", StringComparison.Ordinal);

        oldPrefix = (oldUnc ? @"\\" : string.Empty) + string.Join('\\', oldParts.Take(oldPrefixParts)) + "\\";
        newPrefix = (newUnc ? @"\\" : string.Empty) + string.Join('\\', newParts.Take(newPrefixParts)) + "\\";

        return !string.Equals(oldPrefix, newPrefix, StringComparison.OrdinalIgnoreCase);
    }

    public static List<(string Prefix, int Count)> GetCommonBrokenPrefixes(IEnumerable<ShortcutItem> items)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in items.Where(i => !i.IsFixed && !string.IsNullOrWhiteSpace(i.TargetPath)))
        {
            string[] parts = item.TargetPath.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            bool isUnc = item.TargetPath.StartsWith(@"\\", StringComparison.Ordinal);

            if (parts.Length >= 2)
            {
                string level1 = (isUnc ? @"\\" : string.Empty) + parts[0] + "\\";
                counts[level1] = counts.GetValueOrDefault(level1) + 1;
            }
            if (parts.Length >= 3)
            {
                string level2 = (isUnc ? @"\\" : string.Empty) + parts[0] + "\\" + parts[1] + "\\";
                counts[level2] = counts.GetValueOrDefault(level2) + 1;
            }
        }

        return counts
            .OrderByDescending(kv => kv.Value)
            .ThenByDescending(kv => kv.Key.Length)
            .Take(6)
            .Select(kv => (kv.Key, kv.Value))
            .ToList();
    }

    public Task<int> AutoLocateTargetsAsync(
        IReadOnlyList<ShortcutItem> itemsToLocate,
        string searchRootFolder,
        IProgress<(int indexedFiles, string status)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            var targets = itemsToLocate
                .Where(i => !i.IsFixed && !string.IsNullOrWhiteSpace(i.TargetFileName))
                .ToList();

            if (targets.Count == 0)
                return 0;

            var wantedFileNames = new HashSet<string>(
                targets.Where(t => !t.TargetLooksLikeFolder).Select(t => t.TargetFileName),
                StringComparer.OrdinalIgnoreCase);

            var wantedFolderNames = new HashSet<string>(
                targets.Where(t => t.TargetLooksLikeFolder).Select(t => t.TargetFileName),
                StringComparer.OrdinalIgnoreCase);

            var foundFiles = new ConcurrentDictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var foundFolders = new ConcurrentDictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

            var skippedDirNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "$RECYCLE.BIN",
                "System Volume Information",
                "WinSxS",
                "node_modules",
                ".git"
            };

            int indexed = 0;
            var dirQueue = new Stack<string>();
            dirQueue.Push(searchRootFolder);

            var singleLevelEnum = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
                ReturnSpecialDirectories = false,
                AttributesToSkip = FileAttributes.ReparsePoint
            };

            while (dirQueue.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string currentDir = dirQueue.Pop();

                if (wantedFileNames.Count > 0)
                {
                    try
                    {
                        foreach (string file in Directory.EnumerateFiles(currentDir, "*", singleLevelEnum))
                        {
                            indexed++;
                            if (indexed % 2000 == 0)
                            {
                                progress?.Report((indexed, $"Aranıyor ({indexed:N0} dosya tarandı)..."));
                            }

                            string fileName = Path.GetFileName(file);
                            if (wantedFileNames.Contains(fileName))
                            {
                                var list = foundFiles.GetOrAdd(fileName, _ => []);
                                if (list.Count < 30)
                                    list.Add(file);
                            }
                        }
                    }
                    catch
                    {
                        // Ignore inaccessible directories
                    }
                }

                try
                {
                    foreach (string subDir in Directory.EnumerateDirectories(currentDir, "*", singleLevelEnum))
                    {
                        string dirName = Path.GetFileName(subDir);
                        if (skippedDirNames.Contains(dirName))
                            continue;

                        if (wantedFolderNames.Contains(dirName))
                        {
                            var list = foundFolders.GetOrAdd(dirName, _ => []);
                            if (list.Count < 30)
                                list.Add(subDir);
                        }

                        dirQueue.Push(subDir);
                    }
                }
                catch
                {
                    // Ignore inaccessible directories
                }
            }

            int matchedCount = 0;
            foreach (var item in targets)
            {
                var pool = item.TargetLooksLikeFolder ? foundFolders : foundFiles;
                if (!pool.TryGetValue(item.TargetFileName, out var candidates) || candidates.Count == 0)
                    continue;

                string bestMatch = candidates.Count == 1
                    ? candidates[0]
                    : PickBestPathMatch(item.TargetPath, candidates);

                item.ProposedTargetPath = bestMatch;
                matchedCount++;
            }

            progress?.Report((indexed, $"{matchedCount} kısayol için eşleşen hedef bulundu."));
            return matchedCount;
        }, cancellationToken);
    }

    private static string PickBestPathMatch(string originalTargetPath, List<string> candidates)
    {
        string[] oldSegments = originalTargetPath.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);

        string best = candidates[0];
        int bestScore = -1;

        foreach (string candidate in candidates)
        {
            string[] newSegments = candidate.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            int score = 0;

            int depth = 1;
            while (oldSegments.Length - 1 - depth >= 0 && newSegments.Length - 1 - depth >= 0)
            {
                if (string.Equals(
                        oldSegments[oldSegments.Length - 1 - depth],
                        newSegments[newSegments.Length - 1 - depth],
                        StringComparison.OrdinalIgnoreCase))
                {
                    score += (10 - Math.Min(depth, 8)) * 10;
                }
                depth++;
            }

            var oldTokens = oldSegments.Take(Math.Max(0, oldSegments.Length - 1))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (string token in newSegments.Take(Math.Max(0, newSegments.Length - 1)))
            {
                if (oldTokens.Contains(token))
                    score += 5;
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = candidate;
            }
        }

        return best;
    }
}
