using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;

namespace ShortcutFinder.Models;

public enum ShortcutIssueKind
{
    MissingTarget,
    MissingDrive,
    UnreachableNetwork,
    MissingWorkingDirectory,
    Fixed
}

public sealed class ShortcutItem : INotifyPropertyChanged
{
    private bool _isSelected = true;
    private string _targetPath = string.Empty;
    private string _rawTargetPath = string.Empty;
    private string _workingDirectory = string.Empty;
    private string _arguments = string.Empty;
    private string _description = string.Empty;
    private string _iconLocation = string.Empty;
    private int _iconIndex;
    private string _proposedTargetPath = string.Empty;
    private string _predictionNote = string.Empty;
    private bool _isAutoPredicted;
    private ShortcutIssueKind _issueKind;
    private string _statusText = string.Empty;

    public string ShortcutPath { get; init; } = string.Empty;

    public string ShortcutName => Path.GetFileNameWithoutExtension(ShortcutPath);

    public string ShortcutFileName => Path.GetFileName(ShortcutPath);

    public string ShortcutFolder => Path.GetDirectoryName(ShortcutPath) ?? string.Empty;

    /// <summary>
    /// True if the original target looked like a directory (no extension) or user picked a folder.
    /// </summary>
    public bool TargetLooksLikeFolder =>
        !string.IsNullOrWhiteSpace(TargetPath) && string.IsNullOrEmpty(Path.GetExtension(TargetPath));

    public string TargetFileName =>
        string.IsNullOrWhiteSpace(TargetPath)
            ? string.Empty
            : Path.GetFileName(TargetPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

    public bool IsSelected
    {
        get => _isSelected;
        set => SetField(ref _isSelected, value);
    }

    public string TargetPath
    {
        get => _targetPath;
        set
        {
            if (SetField(ref _targetPath, value))
            {
                OnPropertyChanged(nameof(TargetFileName));
                OnPropertyChanged(nameof(TargetLooksLikeFolder));
            }
        }
    }

    public string RawTargetPath
    {
        get => _rawTargetPath;
        set => SetField(ref _rawTargetPath, value);
    }

    public string WorkingDirectory
    {
        get => _workingDirectory;
        set => SetField(ref _workingDirectory, value);
    }

    public string Arguments
    {
        get => _arguments;
        set => SetField(ref _arguments, value);
    }

    public string Description
    {
        get => _description;
        set => SetField(ref _description, value);
    }

    public string IconLocation
    {
        get => _iconLocation;
        set => SetField(ref _iconLocation, value);
    }

    public int IconIndex
    {
        get => _iconIndex;
        set => SetField(ref _iconIndex, value);
    }

    public string ProposedTargetPath
    {
        get => _proposedTargetPath;
        set
        {
            if (SetField(ref _proposedTargetPath, value))
            {
                OnPropertyChanged(nameof(HasProposal));
                OnPropertyChanged(nameof(IsProposedTargetValid));
            }
        }
    }

    public string PredictionNote
    {
        get => _predictionNote;
        set => SetField(ref _predictionNote, value);
    }

    public bool IsAutoPredicted
    {
        get => _isAutoPredicted;
        set => SetField(ref _isAutoPredicted, value);
    }

    public bool HasProposal => !string.IsNullOrWhiteSpace(ProposedTargetPath);

    public bool IsProposedTargetValid =>
        !string.IsNullOrWhiteSpace(ProposedTargetPath) &&
        (File.Exists(Environment.ExpandEnvironmentVariables(ProposedTargetPath)) ||
         Directory.Exists(Environment.ExpandEnvironmentVariables(ProposedTargetPath)));

    public ShortcutIssueKind IssueKind
    {
        get => _issueKind;
        set
        {
            if (SetField(ref _issueKind, value))
            {
                OnPropertyChanged(nameof(IsFixed));
                OnPropertyChanged(nameof(IssueBadgeColor));
            }
        }
    }

    public bool IsFixed => IssueKind == ShortcutIssueKind.Fixed;

    public string StatusText
    {
        get => _statusText;
        set => SetField(ref _statusText, value);
    }

    public string IssueBadgeColor => IssueKind switch
    {
        ShortcutIssueKind.Fixed => "#10B981",
        ShortcutIssueKind.MissingDrive => "#F59E0B",
        ShortcutIssueKind.UnreachableNetwork => "#F97316",
        ShortcutIssueKind.MissingWorkingDirectory => "#3B82F6",
        _ => "#EF4444"
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }
}

public sealed record ScanSummary(
    int TotalShortcutsScanned,
    IReadOnlyList<ShortcutItem> BrokenShortcuts,
    int AutoPredictedCount,
    string? TopMigrationHint,
    int SkippedVirtualOrSystemCount,
    TimeSpan Elapsed);

public sealed record UndoBatch(
    string Description,
    IReadOnlyList<(string ShortcutPath, byte[] OriginalBytes, string OldTarget, string OldWorkingDir, ShortcutIssueKind OldIssue, string OldStatus)> Entries);
