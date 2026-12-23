using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using ShortcutFinder.Interop;
using ShortcutFinder.Models;
using ShortcutFinder.Services;

namespace ShortcutFinder;

public sealed class HexToBrushConverter : IValueConverter
{
    private static readonly BrushConverter Converter = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string hex && !string.IsNullOrWhiteSpace(hex))
        {
            try
            {
                if (Converter.ConvertFromString(hex) is SolidColorBrush brush)
                {
                    brush.Freeze();
                    return brush;
                }
            }
            catch
            {
                // Fallback below
            }
        }
        return Brushes.Crimson;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public partial class MainWindow : Window
{
    private readonly ShortcutService _service = new();
    private readonly ObservableCollection<ShortcutItem> _items = [];
    private readonly ICollectionView _itemsView;

    private CancellationTokenSource? _activeCts;
    private int _lastTotalScanned;
    private int _sessionFixedCount;
    private string? _lastMigrationHint;
    private bool _suppressEditEvents;

    public MainWindow()
    {
        InitializeComponent();

        _itemsView = CollectionViewSource.GetDefaultView(_items);
        _itemsView.Filter = FilterShortcutItem;
        GridShortcuts.ItemsSource = _itemsView;

        TxtFolderPath.Text = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    }

    private bool FilterShortcutItem(object obj)
    {
        if (obj is not ShortcutItem item)
            return false;

        string query = TxtSearchFilter.Text.Trim();
        if (string.IsNullOrEmpty(query))
            return true;

        return item.ShortcutName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               item.TargetPath.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               item.ProposedTargetPath.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               item.ShortcutFolder.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               item.StatusText.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            return;

        if (e.Data.GetData(DataFormats.FileDrop) is not string[] dropped || dropped.Length == 0)
            return;

        string first = dropped[0];
        string? folder = Directory.Exists(first) ? first : Path.GetDirectoryName(first);
        if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
        {
            TxtFolderPath.Text = folder;
            await StartScanAsync();
        }
    }

    private void BtnBrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Kısayolların taranacağı klasörü seçin"
        };

        if (Directory.Exists(TxtFolderPath.Text))
        {
            dlg.InitialDirectory = TxtFolderPath.Text;
        }

        if (dlg.ShowDialog(this) == true)
        {
            TxtFolderPath.Text = dlg.FolderName;
        }
    }

    private async void BtnPresetFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string preset })
            return;

        string path = preset switch
        {
            "Desktop" => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            "CommonDesktop" => Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
            "StartMenu" => Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            "CommonStartMenu" => Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
            _ => string.Empty
        };

        if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
        {
            TxtFolderPath.Text = path;
            await StartScanAsync();
        }
    }

    private async void TxtFolderPath_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            await StartScanAsync();
        }
    }

    private async void BtnScan_Click(object sender, RoutedEventArgs e)
    {
        if (_activeCts is not null)
        {
            _activeCts.Cancel();
            return;
        }

        await StartScanAsync();
    }

    private async Task StartScanAsync()
    {
        if (_activeCts is not null)
            return;

        string folder = TxtFolderPath.Text.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            MessageBox.Show(
                this,
                "Lütfen geçerli bir klasör yolu seçin veya girin.",
                "Klasör Bulunamadı",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        _activeCts = new CancellationTokenSource();
        SetBusyState(true, "Kısayollar taranıyor ve diğer sürücülerdeki olası yeni konumlar kontrol ediliyor...");

        _items.Clear();
        _sessionFixedCount = 0;
        _lastMigrationHint = null;
        SmartPredictionBanner.Visibility = Visibility.Collapsed;
        UpdateEmptyState("⏳", "Klasör taranıyor, lütfen bekleyin...", folder, visible: true);

        bool includeSubfolders = ChkSubfolders.IsChecked == true;
        bool includeBrokenWorkDir = ChkBrokenWorkDir.IsChecked == true;

        var progress = new Progress<(int scanned, int broken, string currentFile)>(p =>
        {
            _lastTotalScanned = p.scanned;
            TxtStatusBar.Text = string.IsNullOrEmpty(p.currentFile)
                ? $"Tarama tamamlandı ({p.scanned} kısayol incelendi)."
                : $"Taranıyor ({p.scanned}): {p.currentFile}";
            TxtSummaryCounts.Text = $"Taranan: {p.scanned}  |  Bozuk: {p.broken}  |  Onarılan: {_sessionFixedCount}";
        });

        try
        {
            var summary = await _service.ScanFolderAsync(
                folder,
                includeSubfolders,
                includeBrokenWorkDir,
                progress,
                _activeCts.Token);

            _lastTotalScanned = summary.TotalShortcutsScanned;
            _lastMigrationHint = summary.TopMigrationHint;

            foreach (var broken in summary.BrokenShortcuts)
            {
                _items.Add(broken);
            }

            ChkSelectAll.IsChecked = _items.Count > 0;
            RefreshBulkPrefixChips();

            if (_items.Count == 0)
            {
                string title = summary.TotalShortcutsScanned == 0
                    ? "Bu klasörde hiç kısayol (.lnk) dosyası bulunamadı."
                    : $"Harika! Taranan {summary.TotalShortcutsScanned} kısayolun tamamı sorunsuz çalışıyor.";
                UpdateEmptyState("✅", title, folder, visible: true);
                TxtStatusBar.Text = $"Tamamlandı ({summary.Elapsed.TotalSeconds:F1} sn) — Bozuk kısayol yok.";
            }
            else
            {
                UpdateEmptyState("", "", "", visible: false);
                GridShortcuts.SelectedIndex = 0;
                TxtStatusBar.Text = summary.AutoPredictedCount > 0
                    ? $"Tamamlandı ({summary.Elapsed.TotalSeconds:F1} sn) — {_items.Count} bozuk kısayoldan {summary.AutoPredictedCount} tanesinin yeni sürücü/klasör konumu otomatik tahmin edildi!"
                    : $"Tamamlandı ({summary.Elapsed.TotalSeconds:F1} sn) — {summary.TotalShortcutsScanned} kısayoldan {_items.Count} tanesi çalışmıyor.";
            }
        }
        catch (OperationCanceledException)
        {
            TxtStatusBar.Text = "Tarama kullanıcı tarafından durduruldu.";
            if (_items.Count == 0)
            {
                UpdateEmptyState("⏹", "Tarama durduruldu.", "Yeniden taramak için 'Kısayolları Tara' düğmesine tıklayın.", visible: true);
            }
        }
        catch (Exception ex)
        {
            TxtStatusBar.Text = "Tarama sırasında hata oluştu.";
            MessageBox.Show(this, $"Tarama hatası:\n{ex.Message}", "Hata", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _activeCts.Dispose();
            _activeCts = null;
            SetBusyState(false);
            RefreshActionButtons();
        }
    }

    private void SetBusyState(bool isBusy, string? statusText = null)
    {
        BtnScan.Content = isBusy ? "⏹ Durdur" : "🔍 Kısayolları Tara";
        BtnBrowseFolder.IsEnabled = !isBusy;
        TxtFolderPath.IsEnabled = !isBusy;
        ScanProgressBar.Visibility = isBusy ? Visibility.Visible : Visibility.Collapsed;
        if (statusText is not null)
        {
            TxtStatusBar.Text = statusText;
        }
    }

    private void UpdateEmptyState(string icon, string title, string subtitle, bool visible)
    {
        bool showEmoji = !string.IsNullOrEmpty(icon);
        ImgEmptyLogo.Visibility = showEmoji ? Visibility.Collapsed : Visibility.Visible;
        TxtEmptyIcon.Visibility = showEmoji ? Visibility.Visible : Visibility.Collapsed;
        TxtEmptyIcon.Text = icon;
        TxtEmptyTitle.Text = title;
        TxtEmptySubtitle.Text = subtitle;
        EmptyStateOverlay.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshActionButtons()
    {
        int brokenRemaining = _items.Count(i => !i.IsFixed);
        int validProposals = _items.Count(i => i.IsSelected && !i.IsFixed && i.IsProposedTargetValid);
        int autoPredictedRemaining = _items.Count(i => !i.IsFixed && i.IsAutoPredicted && i.IsProposedTargetValid);
        int selectedCount = _items.Count(i => i.IsSelected);

        BtnAutoLocate.IsEnabled = _activeCts is null && brokenRemaining > 0;
        BtnToggleBulkReplace.IsEnabled = _activeCts is null && _items.Count > 0;
        BtnApplyProposals.IsEnabled = _activeCts is null && validProposals > 0;
        BtnApplyProposals.Content = $"✓ Önerilenleri Onar ({validProposals})";

        // Update smart cross-drive prediction banner
        if (_activeCts is null && autoPredictedRemaining > 0)
        {
            SmartPredictionBanner.Visibility = Visibility.Visible;
            string hintPart = !string.IsNullOrWhiteSpace(_lastMigrationHint) ? $" ({_lastMigrationHint})" : "";
            TxtSmartBannerTitle.Text = $"✨ Akıllı Sürücü ve Klasör Tahmini{hintPart}";
            TxtSmartBannerDesc.Text =
                $"{autoPredictedRemaining} bozuk kısayolun hedefi diğer sürücülerde aynı klasör yapısında otomatik bulundu ve önerilere eklendi.";
            BtnApplySmartPredictions.IsEnabled = validProposals > 0;
            BtnApplySmartPredictions.Content = $"✓ Bulunanları Tek Tıkla Onar ({validProposals})";
        }
        else
        {
            SmartPredictionBanner.Visibility = Visibility.Collapsed;
        }

        BtnDeleteSelected.IsEnabled = _activeCts is null && selectedCount > 0;
        BtnDeleteSelected.Content = selectedCount > 0 ? $"🗑 Seçilileri Sil ({selectedCount})" : "🗑 Seçilileri Sil";

        BtnUndo.IsEnabled = _activeCts is null && _service.CanUndo;
        BtnUndo.ToolTip = _service.CanUndo
            ? $"Geri Al: {_service.NextUndoDescription}"
            : "Geri alınacak işlem yok";

        TxtSummaryCounts.Text = $"Taranan: {_lastTotalScanned}  |  Bozuk: {brokenRemaining}  |  Onarılan: {_sessionFixedCount}";
    }

    private void RefreshBulkPrefixChips()
    {
        WrapPrefixChips.Children.Clear();
        var prefixes = ShortcutService.GetCommonBrokenPrefixes(_items);

        PrefixSuggestionsRow.Visibility = prefixes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var (prefix, count) in prefixes)
        {
            var chip = new Button
            {
                Content = $"{prefix} ({count})",
                Style = (Style)FindResource("ChipButton"),
                Margin = new Thickness(0, 2, 6, 2),
                Tag = prefix
            };
            chip.Click += (_, _) =>
            {
                TxtBulkOldPrefix.Text = prefix;
                if (string.IsNullOrWhiteSpace(TxtBulkNewPrefix.Text))
                {
                    TxtBulkNewPrefix.Text = prefix;
                    TxtBulkNewPrefix.Focus();
                    TxtBulkNewPrefix.SelectAll();
                }
            };
            WrapPrefixChips.Children.Add(chip);
        }
    }

    private void TxtSearchFilter_TextChanged(object sender, TextChangedEventArgs e)
    {
        _itemsView.Refresh();
    }

    private void ChkSelectAll_Click(object sender, RoutedEventArgs e)
    {
        bool check = ChkSelectAll.IsChecked == true;
        foreach (var item in _itemsView.Cast<ShortcutItem>())
        {
            item.IsSelected = check;
        }
        RefreshActionButtons();
    }

    private void RowCheckBox_Click(object sender, RoutedEventArgs e)
    {
        RefreshActionButtons();
    }

    private void GridShortcuts_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _suppressEditEvents = true;
        try
        {
            if (GridShortcuts.SelectedItem is ShortcutItem selected)
            {
                InspectorCard.IsEnabled = true;
                TxtSelectedShortcutPath.Text = selected.ShortcutPath;
                TxtEditTarget.Text = !string.IsNullOrWhiteSpace(selected.ProposedTargetPath)
                    ? selected.ProposedTargetPath
                    : selected.TargetPath;
                TxtEditWorkingDir.Text = selected.WorkingDirectory;
                TxtEditArguments.Text = selected.Arguments;
                UpdateTargetValidityBadge();
            }
            else
            {
                InspectorCard.IsEnabled = false;
                TxtSelectedShortcutPath.Text = "(Tablodan bir kısayol seçin)";
                TxtEditTarget.Text = string.Empty;
                TxtEditWorkingDir.Text = string.Empty;
                TxtEditArguments.Text = string.Empty;
                TxtTargetValidity.Text = string.Empty;
            }
        }
        finally
        {
            _suppressEditEvents = false;
        }
    }

    private void TxtEditTarget_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateTargetValidityBadge();

        if (_suppressEditEvents || GridShortcuts.SelectedItem is not ShortcutItem selected)
            return;

        string candidate = TxtEditTarget.Text.Trim().Trim('"');
        string expanded = Environment.ExpandEnvironmentVariables(candidate);
        if (File.Exists(expanded))
        {
            TxtEditWorkingDir.Text = Path.GetDirectoryName(expanded) ?? string.Empty;
        }
        else if (Directory.Exists(expanded))
        {
            TxtEditWorkingDir.Text = expanded;
        }
        else if (string.IsNullOrWhiteSpace(TxtEditWorkingDir.Text))
        {
            TxtEditWorkingDir.Text = selected.WorkingDirectory;
        }
    }

    private void UpdateTargetValidityBadge()
    {
        string raw = TxtEditTarget.Text.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(raw))
        {
            TxtTargetValidity.Text = "";
            return;
        }

        string expanded = Environment.ExpandEnvironmentVariables(raw);
        if (File.Exists(expanded))
        {
            TxtTargetValidity.Text = "✓ Dosya mevcut";
            TxtTargetValidity.Foreground = (Brush)FindResource("AccentGreenBrush");
        }
        else if (Directory.Exists(expanded))
        {
            TxtTargetValidity.Text = "✓ Klasör mevcut";
            TxtTargetValidity.Foreground = (Brush)FindResource("AccentGreenBrush");
        }
        else
        {
            TxtTargetValidity.Text = "✕ Bulunamadı";
            TxtTargetValidity.Foreground = (Brush)FindResource("AccentAmberBrush");
        }
    }

    private void GridShortcuts_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (GridShortcuts.SelectedItem is not ShortcutItem selected)
            return;

        if (selected.TargetLooksLikeFolder)
            PickNewFolderForSelected(autoApply: false);
        else
            PickNewFileForSelected(autoApply: false);
    }

    private void BtnPickNewFile_Click(object sender, RoutedEventArgs e)
    {
        PickNewFileForSelected(autoApply: sender is MenuItem);
    }

    private void BtnPickNewFolder_Click(object sender, RoutedEventArgs e)
    {
        PickNewFolderForSelected(autoApply: sender is MenuItem);
    }

    private void PickNewFileForSelected(bool autoApply)
    {
        if (GridShortcuts.SelectedItem is not ShortcutItem selected)
            return;

        string targetExt = Path.GetExtension(selected.TargetPath);
        string targetFileName = selected.TargetFileName;

        string filter = !string.IsNullOrWhiteSpace(targetFileName) && !string.IsNullOrWhiteSpace(targetExt)
            ? $"Aranan Dosya ({targetFileName})|{targetFileName}|Aynı Tür (*{targetExt})|*{targetExt}|Tüm Dosyalar (*.*)|*.*"
            : "Tüm Dosyalar (*.*)|*.*|Uygulamalar (*.exe)|*.exe";

        var dlg = new OpenFileDialog
        {
            Title = $"'{selected.ShortcutName}' için yeni hedef dosyayı seçin",
            Filter = filter,
            FilterIndex = !string.IsNullOrWhiteSpace(targetFileName) && !string.IsNullOrWhiteSpace(targetExt) ? 3 : 1,
            FileName = targetFileName,
            DereferenceLinks = false
        };

        string? startDir = FindNearestExistingDirectory(selected.ProposedTargetPath)
                           ?? FindNearestExistingDirectory(selected.TargetPath);
        if (!string.IsNullOrWhiteSpace(startDir))
        {
            dlg.InitialDirectory = startDir;
        }

        if (dlg.ShowDialog(this) == true)
        {
            TxtEditTarget.Text = dlg.FileName;
            TxtEditWorkingDir.Text = Path.GetDirectoryName(dlg.FileName) ?? string.Empty;
            if (autoApply)
            {
                ApplySingleFixOnSelected();
            }
        }
    }

    private void PickNewFolderForSelected(bool autoApply)
    {
        if (GridShortcuts.SelectedItem is not ShortcutItem selected)
            return;

        var dlg = new OpenFolderDialog
        {
            Title = $"'{selected.ShortcutName}' için yeni hedef klasörü seçin"
        };

        string? startDir = FindNearestExistingDirectory(selected.ProposedTargetPath)
                           ?? FindNearestExistingDirectory(selected.TargetPath);
        if (!string.IsNullOrWhiteSpace(startDir))
        {
            dlg.InitialDirectory = startDir;
        }

        if (dlg.ShowDialog(this) == true)
        {
            TxtEditTarget.Text = dlg.FolderName;
            TxtEditWorkingDir.Text = dlg.FolderName;
            if (autoApply)
            {
                ApplySingleFixOnSelected();
            }
        }
    }

    private static string? FindNearestExistingDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        string? current = Environment.ExpandEnvironmentVariables(path);
        while (!string.IsNullOrWhiteSpace(current))
        {
            if (Directory.Exists(current))
                return current;
            current = Path.GetDirectoryName(current);
        }

        return null;
    }

    private void BtnFixSingle_Click(object sender, RoutedEventArgs e)
    {
        ApplySingleFixOnSelected();
    }

    private void ApplySingleFixOnSelected()
    {
        if (GridShortcuts.SelectedItem is not ShortcutItem selected)
            return;

        string oldTarget = selected.TargetPath;
        bool wasAlreadyFixed = selected.IsFixed;
        string newTarget = TxtEditTarget.Text.Trim().Trim('"');
        string? newWorkDir = string.IsNullOrWhiteSpace(TxtEditWorkingDir.Text) ? null : TxtEditWorkingDir.Text.Trim();
        string newArgs = TxtEditArguments.Text;

        if (!_service.FixShortcut(selected, newTarget, out string? error, newWorkDir, newArgs))
        {
            MessageBox.Show(this, error ?? "Kısayol onarılamadı.", "Onarım Hatası", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!wasAlreadyFixed)
            _sessionFixedCount++;

        TxtStatusBar.Text = $"'{selected.ShortcutName}' başarıyla yeni hedefe bağlandı.";
        RefreshBulkPrefixChips();
        RefreshActionButtons();

        var siblingMatches = ShortcutService.FindSiblingMatchesFromPrefixShift(
            oldTarget,
            newTarget,
            _items.Where(i => i != selected),
            out string oldPrefix,
            out string newPrefix);

        if (siblingMatches.Count > 0)
        {
            var answer = MessageBox.Show(
                this,
                $"Benzer klasör/sürücü değişikliği algılandı:\n\n" +
                $"Eski Konum:  {oldPrefix}\n" +
                $"Yeni Konum:  {newPrefix}\n\n" +
                $"Listede yeni konumda dosyası doğrulanan {siblingMatches.Count} bozuk kısayol daha var.\n" +
                $"Onları da tek tıkla şimdi onarmak ister misiniz?",
                "Akıllı Toplu Onarım Önerisi",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (answer == MessageBoxResult.Yes)
            {
                var batchResult = _service.ApplyBatchFixes(siblingMatches, $"Akıllı konum güncelleme ({oldPrefix} -> {newPrefix})");
                _sessionFixedCount += batchResult.FixedCount;
                TxtStatusBar.Text = $"{batchResult.FixedCount + 1} kısayol akıllı konum eşleştirmesiyle onarıldı!";
                RefreshBulkPrefixChips();
                RefreshActionButtons();
            }
            else
            {
                foreach (var (sib, suggested) in siblingMatches)
                {
                    sib.ProposedTargetPath = suggested;
                }
                TxtStatusBar.Text = $"{siblingMatches.Count} benzer kısayol için 'Önerilen Yeni Hedef' sütunu dolduruldu.";
                RefreshActionButtons();
            }
        }
    }

    private async void BtnAutoLocate_Click(object sender, RoutedEventArgs e)
    {
        var candidates = _items.Where(i => i.IsSelected && !i.IsFixed).ToList();
        if (candidates.Count == 0)
        {
            candidates = _items.Where(i => !i.IsFixed).ToList();
        }

        if (candidates.Count == 0)
            return;

        var dlg = new OpenFolderDialog
        {
            Title = "Taşınan hedef dosyaların aranacağı klasörü veya sürücüyü seçin"
        };

        if (dlg.ShowDialog(this) != true)
            return;

        _activeCts = new CancellationTokenSource();
        SetBusyState(true, $"'{dlg.FolderName}' içinde taşınan hedefler aranıyor...");
        RefreshActionButtons();

        var progress = new Progress<(int indexedFiles, string status)>(p =>
        {
            TxtStatusBar.Text = p.status;
        });

        try
        {
            int foundCount = await _service.AutoLocateTargetsAsync(candidates, dlg.FolderName, progress, _activeCts.Token);

            if (foundCount == 0)
            {
                MessageBox.Show(
                    this,
                    $"Seçilen klasörde ({dlg.FolderName}) bozuk kısayolların hedef dosya adlarıyla eşleşen sonuç bulunamadı.",
                    "Eşleşme Bulunamadı",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                TxtStatusBar.Text = "Otomatik aramada eşleşen hedef bulunamadı.";
            }
            else
            {
                if (GridShortcuts.SelectedItem is ShortcutItem sel && !string.IsNullOrWhiteSpace(sel.ProposedTargetPath))
                {
                    TxtEditTarget.Text = sel.ProposedTargetPath;
                }

                var answer = MessageBox.Show(
                    this,
                    $"'{dlg.FolderName}' içinde {foundCount} kısayol için yeni hedef bulundu ve tabloda 'Önerilen Yeni Hedef' sütununa yazıldı.\n\n" +
                    $"Bulunan {foundCount} kısayolu hemen şimdi onarmak ister misiniz?\n" +
                    $"('Hayır' derseniz tablodan önerileri inceleyip daha sonra 'Önerilenleri Onar' düğmesine basabilirsiniz.)",
                    "Hedefler Bulundu",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);

                if (answer == MessageBoxResult.Yes)
                {
                    ApplyAllValidProposals();
                }
                else
                {
                    TxtStatusBar.Text = $"{foundCount} öneri tabloya eklendi. Onaylamak için 'Önerilenleri Onar' düğmesini kullanın.";
                }
            }
        }
        catch (OperationCanceledException)
        {
            TxtStatusBar.Text = "Otomatik hedef arama durduruldu.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Arama sırasında hata oluştu:\n{ex.Message}", "Hata", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _activeCts.Dispose();
            _activeCts = null;
            SetBusyState(false);
            RefreshActionButtons();
        }
    }

    private void BtnToggleBulkReplace_Click(object sender, RoutedEventArgs e)
    {
        bool opening = BulkReplacePanel.Visibility != Visibility.Visible;
        BulkReplacePanel.Visibility = opening ? Visibility.Visible : Visibility.Collapsed;
        if (opening)
        {
            RefreshBulkPrefixChips();
            TxtBulkOldPrefix.Focus();
        }
    }

    private void BtnPickBulkNewFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Yeni kök klasörü seçin"
        };

        if (dlg.ShowDialog(this) == true)
        {
            string chosen = dlg.FolderName;
            if (TxtBulkOldPrefix.Text.EndsWith('\\') && !chosen.EndsWith('\\'))
            {
                chosen += "\\";
            }
            TxtBulkNewPrefix.Text = chosen;
        }
    }

    private List<(ShortcutItem Item, string NewTarget)> ComputeBulkReplacements(out int skippedNotExisting)
    {
        skippedNotExisting = 0;
        var results = new List<(ShortcutItem, string)>();

        string oldText = TxtBulkOldPrefix.Text.Trim().Trim('"');
        string newText = TxtBulkNewPrefix.Text.Trim().Trim('"');
        if (string.IsNullOrEmpty(oldText) || string.IsNullOrEmpty(newText))
            return results;

        if (oldText.EndsWith('\\') && !newText.EndsWith('\\'))
            newText += "\\";
        else if (!oldText.EndsWith('\\') && newText.EndsWith('\\') && oldText.Length > 2)
            newText = newText.TrimEnd('\\');

        bool requireExists = ChkBulkOnlyIfTargetExists.IsChecked == true;

        foreach (var item in _items.Where(i => i.IsSelected && !i.IsFixed))
        {
            int idx = item.TargetPath.IndexOf(oldText, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
                continue;

            string replaced = string.Concat(
                item.TargetPath.AsSpan(0, idx),
                newText,
                item.TargetPath.AsSpan(idx + oldText.Length));

            if (requireExists)
            {
                string expanded = Environment.ExpandEnvironmentVariables(replaced);
                if (!File.Exists(expanded) && !Directory.Exists(expanded))
                {
                    skippedNotExisting++;
                    continue;
                }
            }

            results.Add((item, replaced));
        }

        return results;
    }

    private void BtnPreviewBulkReplace_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(TxtBulkOldPrefix.Text) || string.IsNullOrWhiteSpace(TxtBulkNewPrefix.Text))
        {
            MessageBox.Show(this, "Lütfen hem 'Eski Yol' hem de 'Yeni Yol' alanlarını doldurun.", "Eksik Bilgi", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var matches = ComputeBulkReplacements(out int skippedMissing);
        foreach (var (item, newTarget) in matches)
        {
            item.ProposedTargetPath = newTarget;
        }

        if (GridShortcuts.SelectedItem is ShortcutItem sel && !string.IsNullOrWhiteSpace(sel.ProposedTargetPath))
        {
            TxtEditTarget.Text = sel.ProposedTargetPath;
        }

        TxtStatusBar.Text = skippedMissing > 0
            ? $"Önizleme: {matches.Count} kısayol eşleşti ({skippedMissing} kısayol yeni konumda dosya bulunamadığı için atlandı)."
            : $"Önizleme: {matches.Count} kısayol için yeni hedef önerisi oluşturuldu.";

        RefreshActionButtons();
    }

    private void BtnExecuteBulkReplace_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(TxtBulkOldPrefix.Text) || string.IsNullOrWhiteSpace(TxtBulkNewPrefix.Text))
        {
            MessageBox.Show(this, "Lütfen hem 'Eski Yol' hem de 'Yeni Yol' alanlarını doldurun.", "Eksik Bilgi", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var matches = ComputeBulkReplacements(out int skippedMissing);
        if (matches.Count == 0)
        {
            string msg = skippedMissing > 0
                ? $"Eşleşen {skippedMissing} kısayolun yeni hedefi diskte bulunamadığı için işlem uygulanmadı.\nYeni yolun doğruluğunu kontrol edin."
                : "Seçili bozuk kısayollar arasında belirtilen eski yolu içeren kayıt bulunamadı.";
            MessageBox.Show(this, msg, "Eşleşme Yok", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var res = _service.ApplyBatchFixes(matches, "Toplu yol değiştirme");
        _sessionFixedCount += res.FixedCount;

        TxtStatusBar.Text = res.FailedCount > 0
            ? $"{res.FixedCount} kısayol onarıldı, {res.FailedCount} kısayolda hata oluştu ({res.LastError})."
            : $"{res.FixedCount} kısayol toplu yol değiştirmeyle başarıyla onarıldı!";

        if (GridShortcuts.SelectedItem is ShortcutItem sel)
        {
            TxtEditTarget.Text = sel.TargetPath;
            TxtEditWorkingDir.Text = sel.WorkingDirectory;
        }

        RefreshBulkPrefixChips();
        RefreshActionButtons();
    }

    private void BtnApplyProposals_Click(object sender, RoutedEventArgs e)
    {
        ApplyAllValidProposals();
    }

    private void ApplyAllValidProposals()
    {
        var validBatch = _items
            .Where(i => i.IsSelected && !i.IsFixed && i.IsProposedTargetValid)
            .Select(i => (i, i.ProposedTargetPath))
            .ToList();

        if (validBatch.Count == 0)
            return;

        var res = _service.ApplyBatchFixes(validBatch, "Önerilen hedefleri uygulama");
        _sessionFixedCount += res.FixedCount;

        TxtStatusBar.Text = res.FailedCount > 0
            ? $"{res.FixedCount} kısayol onarıldı, {res.FailedCount} hata: {res.LastError}"
            : $"{res.FixedCount} kısayol başarıyla onarıldı!";

        if (GridShortcuts.SelectedItem is ShortcutItem sel)
        {
            TxtEditTarget.Text = sel.TargetPath;
            TxtEditWorkingDir.Text = sel.WorkingDirectory;
        }

        RefreshBulkPrefixChips();
        RefreshActionButtons();
    }

    private void BtnDeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        var toDelete = _items.Where(i => i.IsSelected).ToList();
        DeleteShortcutItemsWithConfirm(toDelete);
    }

    private void MenuDeleteSingle_Click(object sender, RoutedEventArgs e)
    {
        if (GridShortcuts.SelectedItem is ShortcutItem selected)
        {
            DeleteShortcutItemsWithConfirm([selected]);
        }
    }

    private void DeleteShortcutItemsWithConfirm(IReadOnlyList<ShortcutItem> itemsToDelete)
    {
        if (itemsToDelete.Count == 0)
            return;

        string prompt = itemsToDelete.Count == 1
            ? $"'{itemsToDelete[0].ShortcutFileName}' kısayolu Geri Dönüşüm Kutusu'na gönderilsin mi?"
            : $"Seçili {itemsToDelete.Count} kısayol dosyası Geri Dönüşüm Kutusu'na gönderilsin mi?";

        if (MessageBox.Show(this, prompt, "Geri Dönüşüm Kutusu'na Gönder", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        if (!ShellLinkInterop.SendToRecycleBin(itemsToDelete.Select(i => i.ShortcutPath), out string? err))
        {
            MessageBox.Show(this, err ?? "Silme işlemi başarısız oldu.", "Silme Hatası", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        foreach (var item in itemsToDelete)
        {
            if (!File.Exists(item.ShortcutPath))
            {
                _items.Remove(item);
            }
        }

        if (_items.Count == 0)
        {
            UpdateEmptyState("✅", "Listedeki tüm bozuk kısayollar temizlendi.", "", visible: true);
        }

        TxtStatusBar.Text = $"{itemsToDelete.Count} kısayol Geri Dönüşüm Kutusu'na taşındı.";
        RefreshBulkPrefixChips();
        RefreshActionButtons();
    }

    private void BtnUndo_Click(object sender, RoutedEventArgs e)
    {
        var (restoredCount, desc, err) = _service.UndoLastBatch(_items);
        if (restoredCount > 0)
        {
            _sessionFixedCount = Math.Max(0, _sessionFixedCount - restoredCount);
            TxtStatusBar.Text = $"Geri alındı: {desc} ({restoredCount} kısayol eski haline döndürüldü).";
            if (GridShortcuts.SelectedItem is ShortcutItem sel)
            {
                TxtEditTarget.Text = sel.TargetPath;
                TxtEditWorkingDir.Text = sel.WorkingDirectory;
            }
        }
        else if (err is not null)
        {
            MessageBox.Show(this, err, "Geri Alma", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        RefreshBulkPrefixChips();
        RefreshActionButtons();
    }

    private void BtnRevealShortcut_Click(object sender, RoutedEventArgs e)
    {
        if (GridShortcuts.SelectedItem is ShortcutItem selected)
        {
            ShellLinkInterop.RevealInExplorer(selected.ShortcutPath);
        }
    }
}
