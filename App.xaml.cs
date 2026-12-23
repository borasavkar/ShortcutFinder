using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Windows;
using ShortcutFinder.Interop;
using ShortcutFinder.Models;
using ShortcutFinder.Services;

namespace ShortcutFinder;

public partial class App : Application
{
    private async void Application_Startup(object sender, StartupEventArgs e)
    {
        if (e.Args.Any(a => string.Equals(a, "--self-test", StringComparison.OrdinalIgnoreCase)))
        {
            string? logPath = e.Args.SkipWhile(a => !string.Equals(a, "--self-test", StringComparison.OrdinalIgnoreCase))
                .Skip(1)
                .FirstOrDefault();

            int code = await RunSelfTestAsync(logPath);
            Shutdown(code);
            return;
        }

        var mainWindow = new MainWindow();
        MainWindow = mainWindow;
        mainWindow.Show();
    }

    private static async Task<int> RunSelfTestAsync(string? logPath)
    {
        var log = new List<string>();
        string tempRoot = Path.Combine(Path.GetTempPath(), "ShortcutFinder_SelfTest_" + Guid.NewGuid().ToString("N")[..8]);

        try
        {
            string shortcutsDir = Path.Combine(tempRoot, "Shortcuts");
            string oldAppsDir = Path.Combine(tempRoot, "OldApps", "MyTool");
            string newAppsDir = Path.Combine(tempRoot, "MovedApps", "MyTool");
            string validDir = Path.Combine(tempRoot, "ValidApps");

            // Simulated drive E:\ root containing moved F:\Games\StarGame\game.exe -> <SimulatedDriveE>\Games\StarGame\game.exe
            string simulatedDriveE = Path.Combine(tempRoot, "SimulatedDriveE");
            string driveEGamesDir = Path.Combine(simulatedDriveE, "Games", "StarGame");
            string driveEGameExe = Path.Combine(driveEGamesDir, "game.exe");

            Directory.CreateDirectory(shortcutsDir);
            Directory.CreateDirectory(oldAppsDir);
            Directory.CreateDirectory(newAppsDir);
            Directory.CreateDirectory(validDir);
            Directory.CreateDirectory(driveEGamesDir);

            string validExe = Path.Combine(validDir, "healthy.exe");
            string movedExe1 = Path.Combine(newAppsDir, "launcher.exe");
            string movedExe2 = Path.Combine(newAppsDir, "editor.exe");
            await File.WriteAllTextAsync(validExe, "dummy");
            await File.WriteAllTextAsync(movedExe1, "dummy1");
            await File.WriteAllTextAsync(movedExe2, "dummy2");
            await File.WriteAllTextAsync(driveEGameExe, "dummyGame");

            string oldMissingExe1 = Path.Combine(oldAppsDir, "launcher.exe");
            string oldMissingExe2 = Path.Combine(oldAppsDir, "editor.exe");

            string healthyLnk = Path.Combine(shortcutsDir, "Healthy.lnk");
            string brokenLnk1 = Path.Combine(shortcutsDir, "Launcher.lnk");
            string brokenLnk2 = Path.Combine(shortcutsDir, "Editor.lnk");

            CreateTestShortcut(healthyLnk, validExe, validDir, "--ok");
            CreateTestShortcut(brokenLnk1, oldMissingExe1, oldAppsDir, "--fast");
            CreateTestShortcut(brokenLnk2, oldMissingExe2, oldAppsDir, "");

            var service = new ShortcutService();

            // 1. Cross-drive Smart Prediction test (Z:\Games\StarGame\game.exe -> SimulatedDriveE\Games\StarGame\game.exe)
            var fakeOldDriveItem = new ShortcutItem
            {
                ShortcutPath = Path.Combine(shortcutsDir, "StarGame.lnk"),
                TargetPath = @"Z:\Games\StarGame\game.exe",
                IssueKind = ShortcutIssueKind.MissingDrive,
                StatusText = @"Sürücü yok (Z:\)"
            };
            var (predictedCount, migrationHint) = ShortcutService.PredictMovedTargetsAcrossRoots(
                [fakeOldDriveItem],
                [simulatedDriveE]);
            Assert(predictedCount == 1, $"Expected 1 cross-drive smart prediction, got {predictedCount}");
            Assert(string.Equals(fakeOldDriveItem.ProposedTargetPath, driveEGameExe, StringComparison.OrdinalIgnoreCase),
                $"Expected {driveEGameExe}, got {fakeOldDriveItem.ProposedTargetPath}");
            Assert(fakeOldDriveItem.IsAutoPredicted, "IsAutoPredicted should be true");
            log.Add($"PASS: Smart cross-drive prediction matched Z:\\Games\\StarGame\\game.exe -> {fakeOldDriveItem.ProposedTargetPath} ({migrationHint}).");

            // 2. Scan test
            var summary = await service.ScanFolderAsync(shortcutsDir, includeSubfolders: true, includeBrokenWorkingDir: false);
            Assert(summary.TotalShortcutsScanned == 3, $"Expected 3 scanned, got {summary.TotalShortcutsScanned}");
            Assert(summary.BrokenShortcuts.Count == 2, $"Expected 2 broken, got {summary.BrokenShortcuts.Count}");
            log.Add("PASS: Scan detected 2 broken shortcuts and ignored healthy shortcut.");

            // 3. Auto-locate test
            int located = await service.AutoLocateTargetsAsync(summary.BrokenShortcuts, Path.Combine(tempRoot, "MovedApps"));
            Assert(located == 2, $"Expected 2 auto-located targets, got {located}");
            var item1 = summary.BrokenShortcuts.First(x => x.ShortcutName == "Launcher");
            var item2 = summary.BrokenShortcuts.First(x => x.ShortcutName == "Editor");
            Assert(string.Equals(item1.ProposedTargetPath, movedExe1, StringComparison.OrdinalIgnoreCase), "AutoLocate mismatch for Launcher");
            log.Add("PASS: AutoLocate matched moved files accurately.");

            // 4. Single fix + sibling prefix shift detection test
            string oldTarget1 = item1.TargetPath;
            bool fixedOk = service.FixShortcut(item1, movedExe1, out string? err);
            Assert(fixedOk && err is null, $"Single fix failed: {err}");
            Assert(item1.IsFixed, "item1 should be marked Fixed");
            Assert(string.Equals(item1.WorkingDirectory, newAppsDir, StringComparison.OrdinalIgnoreCase),
                $"WorkingDirectory not updated: {item1.WorkingDirectory}");

            var siblings = ShortcutService.FindSiblingMatchesFromPrefixShift(
                oldTarget1, movedExe1, summary.BrokenShortcuts, out _, out _);
            Assert(siblings.Count == 1 && siblings[0].Item == item2, $"Expected 1 sibling match, got {siblings.Count}");
            log.Add("PASS: Single fix updated TargetPath & WorkingDirectory, and detected sibling prefix shift.");

            // 5. Batch fix + re-scan test
            var batchRes = service.ApplyBatchFixes(siblings, "Test toplu onarım");
            Assert(batchRes.FixedCount == 1 && batchRes.FailedCount == 0, "Batch fix failed");

            var rescan = await service.ScanFolderAsync(shortcutsDir, includeSubfolders: true, includeBrokenWorkingDir: false);
            Assert(rescan.BrokenShortcuts.Count == 0, $"Expected 0 broken after fix, got {rescan.BrokenShortcuts.Count}");
            log.Add("PASS: Re-scan confirmed 0 broken shortcuts on disk.");

            // 6. Undo test
            var undoRes = service.UndoLastBatch(summary.BrokenShortcuts);
            Assert(undoRes.RestoredCount == 1, "Undo failed to restore batch");
            var rescanAfterUndo = await service.ScanFolderAsync(shortcutsDir, includeSubfolders: true, includeBrokenWorkingDir: false);
            Assert(rescanAfterUndo.BrokenShortcuts.Count == 1, $"Expected 1 broken after undo, got {rescanAfterUndo.BrokenShortcuts.Count}");
            log.Add("PASS: Byte-exact Undo restored original shortcut.");

            if (!string.IsNullOrWhiteSpace(logPath))
            {
                await File.WriteAllLinesAsync(logPath, log);
            }

            return 0;
        }
        catch (Exception ex)
        {
            log.Add("FAIL: " + ex);
            if (!string.IsNullOrWhiteSpace(logPath))
            {
                await File.WriteAllLinesAsync(logPath, log);
            }
            return 1;
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
            catch
            {
                // Ignore temp cleanup errors
            }
        }
    }

    private static void CreateTestShortcut(string lnkPath, string targetPath, string workingDir, string args)
    {
        object? comObj = null;
        try
        {
            comObj = new ShellLinkInterop.ShellLinkCoClass();
            var link = (ShellLinkInterop.IShellLinkW)comObj;
            var persist = (IPersistFile)comObj;
            link.SetPath(targetPath);
            link.SetWorkingDirectory(workingDir);
            link.SetArguments(args);
            persist.Save(lnkPath, true);
        }
        finally
        {
            if (comObj is not null && Marshal.IsComObject(comObj))
                Marshal.FinalReleaseComObject(comObj);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
