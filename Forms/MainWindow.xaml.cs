using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using TelegramSavedMessagesArchiver.Data;
using TelegramSavedMessagesArchiver.Helpers;
using TelegramSavedMessagesArchiver.Models;
using TelegramSavedMessagesArchiver.Services;

namespace TelegramSavedMessagesArchiver.Forms;

public partial class MainWindow : Window
{
    private readonly CredentialStore _credentialStore = new();
    private readonly TelegramSessionService _session = new();
    private readonly ActivityLogService _activity = new();
    private readonly AsyncPauseGate _pauseGate = new();
    private readonly UserPreferencesStore _preferencesStore = new();
    private readonly ArchiveRecoveryService _recoveryService = new();
    private readonly ArchiveDeletionService _deletionService = new();
    private readonly ThemeService _themeService = new();
    private readonly CancellationTokenSource _windowLifetime = new();
    private readonly SemaphoreSlim _recoveryGate = new(1, 1);
    private readonly Stopwatch _backupStopwatch = new();
    private readonly Queue<(TimeSpan Elapsed, long Bytes)> _speedSamples = new();
    private readonly DispatcherTimer _progressTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private CancellationTokenSource? _backupCancellation;
    private ArchiveRecoverySnapshot _recovery = new();
    private bool _preferencesReady;
    private bool _recoveryChecked;
    private bool _destinationNeedsInspection;
    private bool _closingAfterStop;
    private int _wizardStep;
    private int _lastPageNumber;
    private TimeSpan _pageStartedAt;
    private long _speedBytes;
    private long _lastCurrentBytes;
    private string? _lastProgressFile;
    private bool _hasSpeedBaseline;
    private string _appearanceMode = "System";
    private ArchiveProgress? _latestProgress;

    public ObservableCollection<string> ActivityEntries { get; } = [];

    public MainWindow()
    {
        InitializeComponent();
        ActivityList.ItemsSource = ActivityEntries;
        var defaultDestination = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Telegram Saved Messages Archive");
        var preferences = _preferencesStore.Load();
        DestinationBox.Text = string.IsNullOrWhiteSpace(preferences.DestinationFolder)
            ? defaultDestination
            : preferences.DestinationFolder;
        if (!string.IsNullOrWhiteSpace(preferences.DestinationFolder))
            ApplySelectedCategories(preferences.SelectedCategories);
        _appearanceMode = preferences.AppearanceMode is "Light" or "Dark" ? preferences.AppearanceMode : "System";
        ThemeCombo.SelectedItem = ThemeCombo.Items.Cast<ComboBoxItem>()
            .First(item => string.Equals(item.Content?.ToString(), _appearanceMode, StringComparison.OrdinalIgnoreCase));
        _themeService.Apply(_appearanceMode);
        _themeService.SystemThemeChanged += ThemeService_SystemThemeChanged;
        _preferencesReady = true;
        SavePreferences();

        _activity.EntryAdded += Activity_EntryAdded;
        _progressTimer.Tick += ProgressTimer_Tick;
        LoadSavedCredentials();
        Loaded += MainWindow_Loaded;
        SetWizardStep(0);
        RefreshBackupControlState();
        SetupStatusText.Text = "Checking the saved archive location…";
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e) => await RefreshRecoveryStateAsync();

    private void ApplySelectedCategories(IEnumerable<string> categories)
    {
        var selected = categories.ToHashSet(StringComparer.OrdinalIgnoreCase);
        PhotoCheck.IsChecked = selected.Contains("Photo");
        VideoCheck.IsChecked = selected.Contains("Video");
        DocumentCheck.IsChecked = selected.Contains("Document");
        AudioCheck.IsChecked = selected.Contains("Audio");
        VoiceCheck.IsChecked = selected.Contains("Voice");
        GifCheck.IsChecked = selected.Contains("GIF");
        StickerCheck.IsChecked = selected.Contains("Sticker");
        OtherCheck.IsChecked = selected.Contains("Other");
    }

    private void LoadSavedCredentials()
    {
        try
        {
            var credentials = _credentialStore.Load();
            if (credentials is null)
                return;

            ApiIdBox.Text = credentials.ApiId.ToString(CultureInfo.InvariantCulture);
            ApiHashBox.Password = credentials.ApiHash;
            PhoneBox.Text = credentials.PhoneNumber ?? "";
            LoginStatus.Text = "Saved API credentials loaded from encrypted local storage.";
        }
        catch
        {
            LoginStatus.Text = "Saved API credentials could not be read. Enter them again to continue.";
        }
    }

    private async void LoginButton_Click(object sender, RoutedEventArgs e)
    {
        LoginButton.IsEnabled = false;
        try
        {
            string? nextStep;
            if (_session.NextLoginStep is null && !_session.IsAuthenticated)
            {
                if (!int.TryParse(ApiIdBox.Text.Trim(), out var apiId))
                    throw new ArgumentException("Enter the numeric Telegram API ID.");

                var credentials = new TelegramCredentials(apiId, ApiHashBox.Password.Trim())
                {
                    PhoneNumber = PhoneBox.Text.Trim()
                };
                _credentialStore.Save(credentials);
                nextStep = await _session.BeginLoginAsync(credentials, PhoneBox.Text.Trim());
            }
            else
            {
                var answer = AnswerPasswordBox.Visibility == Visibility.Visible
                    ? AnswerPasswordBox.Password
                    : AnswerTextBox.Text;
                nextStep = await _session.ContinueLoginAsync(answer);
            }

            if (nextStep is null)
            {
                AnswerPanel.Visibility = Visibility.Collapsed;
                ClearLoginAnswer();
                LoginButton.Content = "Connected";
                AccountStatus.Text = $"Connected as {_session.AccountName}";
                AccountStatus.Foreground = System.Windows.Media.Brushes.ForestGreen;
                LoginStatus.Text = "Authentication complete. The session is reused on this device.";
                SetWizardStep(1);
                return;
            }

            var isPassword = nextStep == "password";
            AnswerPanel.Visibility = Visibility.Visible;
            AnswerLabel.Text = nextStep switch
            {
                "verification_code" => "Verification code from Telegram",
                "password" => "Telegram two-step verification password",
                "email" => "Email address requested by Telegram",
                "email_verification_code" => "Email verification code",
                "name" => "Name requested by Telegram",
                _ => $"Telegram sign-in: {nextStep.Replace('_', ' ')}"
            };
            AnswerTextBox.Visibility = isPassword ? Visibility.Collapsed : Visibility.Visible;
            AnswerPasswordBox.Visibility = isPassword ? Visibility.Visible : Visibility.Collapsed;
            ClearLoginAnswer();
            LoginButton.Content = "Continue sign-in";
            AccountStatus.Text = "Sign-in in progress";
            AccountStatus.Foreground = SystemColors.ControlTextBrush;
            LoginStatus.Text = "Enter the requested value. Codes and passwords are used for this step only.";
            AccountStatus.Foreground = Application.Current.Resources["TextSecondaryBrush"] as System.Windows.Media.Brush;
            if (isPassword)
                AnswerPasswordBox.Focus();
            else
                AnswerTextBox.Focus();
        }
        catch (Exception exception)
        {
            LoginStatus.Text = exception is ArgumentException
                ? exception.Message
                : "Telegram sign-in did not complete. Check the entered value and try again.";
            AccountStatus.Text = "Not connected";
        }
        finally
        {
            LoginButton.IsEnabled = !_session.IsAuthenticated;
            RefreshBackupControlState();
        }
    }

    private void ClearLoginAnswer()
    {
        AnswerTextBox.Clear();
        AnswerPasswordBox.Clear();
    }

    private void ApiLink_Click(object sender, RoutedEventArgs e)
    {
        Process.Start(new ProcessStartInfo("https://my.telegram.org/apps") { UseShellExecute = true });
    }

    private void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        var fallback = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Choose where to store the local Saved Messages archive.",
            DefaultDirectory = Directory.Exists(DestinationBox.Text) ? DestinationBox.Text : fallback,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) == true)
        {
            DestinationBox.Text = dialog.FolderName;
            _ = RefreshRecoveryStateAsync();
        }
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_recoveryChecked || _destinationNeedsInspection)
            await RefreshRecoveryStateAsync();
        if (!_session.IsAuthenticated)
        {
            BackupStatus.Text = "Connect a Telegram account first.";
            return;
        }
        if (string.IsNullOrWhiteSpace(DestinationBox.Text))
        {
            BackupStatus.Text = "Choose an archive destination folder.";
            return;
        }

        var selected = new[]
        {
            PhotoCheck, VideoCheck, DocumentCheck, AudioCheck,
            VoiceCheck, GifCheck, StickerCheck, OtherCheck
        }
        .Where(check => check.IsChecked == true)
        .Select(check => check.Content?.ToString() ?? "")
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (selected.Count == 0)
        {
            BackupStatus.Text = "Select at least one media category.";
            return;
        }

        SavePreferences();

        _backupCancellation?.Dispose();
        _backupCancellation = CancellationTokenSource.CreateLinkedTokenSource(_windowLifetime.Token);
        _pauseGate.Resume();
        _backupStopwatch.Restart();
        _progressTimer.Start();
        _speedSamples.Clear();
        _speedBytes = 0;
        _lastCurrentBytes = 0;
        _lastProgressFile = null;
        _hasSpeedBaseline = false;
        _lastPageNumber = 0;
        _latestProgress = null;
        _recovery = _recovery with { SettingsLocked = true, HasStarted = true };
        SetWizardStep(2);
        SetBackupButtonState(running: true, paused: false);
        ProgressBar.IsIndeterminate = false;
        ProgressBar.Value = 0;
        PageProgressBar.Value = 0;
        ArchiveProgressBar.Value = 0;
        PageEtaText.Text = "Time remaining: calculating…";
        ArchiveEtaText.Text = "Time remaining: calculating after the first page…";
        BackupStatus.Text = "Starting Saved Messages scan…";

        var coordinator = CreateCoordinator();
        var progress = new Progress<ArchiveProgress>(UpdateProgress);
        try
        {
            await coordinator.RunBackupAsync(
                new BackupOptions { DestinationFolder = DestinationBox.Text.Trim(), SelectedCategories = selected },
                progress,
                _backupCancellation.Token);
            BackupStatus.Text = "Backup finished. JSON and HTML exports are ready.";
        }
        catch (OperationCanceledException)
        {
            BackupStatus.Text = "Backup stopped. Incomplete files are saved for recovery.";
        }
        catch (Exception exception)
        {
            BackupStatus.Text = "Backup stopped because of an error.";
            await _activity.WriteAsync("Error", exception.Message, CancellationToken.None);
        }
        finally
        {
            _backupStopwatch.Stop();
            _progressTimer.Stop();
            ProgressBar.IsIndeterminate = false;
            _backupCancellation?.Dispose();
            _backupCancellation = null;
            UpdateElapsedAndSpeed();
            try
            {
                await RefreshRecoveryStateAsync();
            }
            catch
            {
                _recovery = _recovery with { SettingsLocked = false, CanResume = true };
                RefreshBackupControlState();
            }
            if (_closingAfterStop)
                _ = Dispatcher.BeginInvoke(new Action(Close));
        }
    }

    private async void PauseButton_Click(object sender, RoutedEventArgs e)
    {
        _pauseGate.Pause();
        SetBackupButtonState(running: true, paused: true);
        BackupStatus.Text = "Paused at the next transfer chunk.";
        await _activity.WriteAsync("Info", "Backup paused.");
    }

    private async void ResumeButton_Click(object sender, RoutedEventArgs e)
    {
        _pauseGate.Resume();
        SetBackupButtonState(running: true, paused: false);
        BackupStatus.Text = "Backup resumed.";
        await _activity.WriteAsync("Info", "Backup resumed.");
    }

    private async void StopButton_Click(object sender, RoutedEventArgs e)
    {
        if (_backupCancellation is null && _recovery.SettingsLocked)
        {
            await MarkInterruptedRunStoppedAsync();
            return;
        }

        BackupStatus.Text = "Stopping after the current request…";
        _backupCancellation?.Cancel();
        await _activity.WriteAsync("Warning", "Stop requested.");
    }

    private async void ForceEndButton_Click(object sender, RoutedEventArgs e)
    {
        if (_backupCancellation is null)
            return;

        ForceEndButton.IsEnabled = false;
        BackupStatus.Text = "Force ending the active Telegram request…";
        _backupCancellation.Cancel();
        await _activity.WriteAsync("Warning", "Force End requested; closing the Telegram connection.");
        try
        {
            await Task.Run(() => _session.ForceDisconnectAsync());
        }
        catch (Exception exception)
        {
            await _activity.WriteAsync("Warning", $"Telegram connection close reported: {exception.Message}", CancellationToken.None);
        }
        if (!_session.IsAuthenticated)
        {
            AccountStatus.Text = "Telegram connection ended";
            AccountStatus.Foreground = System.Windows.Media.Brushes.DarkOrange;
        }
        if (_backupCancellation is not null)
            ForceEndButton.IsEnabled = true;
    }

    private async void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        ExportButton.IsEnabled = false;
        try
        {
            await CreateCoordinator().ExportAsync(DestinationBox.Text.Trim());
            BackupStatus.Text = "JSON and HTML exports are ready.";
        }
        catch (Exception exception)
        {
            BackupStatus.Text = "Export failed.";
            await _activity.WriteAsync("Error", exception.Message, CancellationToken.None);
        }
        finally
        {
            ExportButton.IsEnabled = _backupCancellation is null;
        }
    }

    private void HelpButton_Click(object sender, RoutedEventArgs e)
    {
        MessageBox.Show(this,
            "Follow the three steps: connect your Telegram account, choose a destination and media categories, then review the backup page. " +
            "The progress page shows elapsed time, recent transfer speed in MiB/s, and estimates for the current page of up to 100 messages and the whole archive. Whole-archive media counts are estimates until the scan reaches the end.\n\n" +
            "The app scans Saved Messages in pages and downloads one media file at a time. A stopped or interrupted run can be resumed from the same destination. Appearance can follow Windows or use Light or Dark mode.\n\n" +
            "Completed files are checked against their recorded size and SHA-256 hash. Partial files are retained and verified against Telegram while resuming. Telegram flood waits are honored automatically. " +
            "Flush cache clears the archive's media folder, database, and exports after two confirmations; unrelated destination files remain. File size and availability depend on what Telegram exposes to your account and the MTProto client.\n\n" +
            "Help and archive data stay local. Never share your Telegram session file or API credentials.",
            "Telegram Saved Messages Archiver — Help", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_backupCancellation is not null)
            return;

        var destination = Path.GetFullPath(DestinationBox.Text.Trim());
        var firstWarning = MessageBox.Show(this,
            $"Delete the saved archive and downloaded media in this location?\n\n{destination}\n\nThis removes the archive database, exports, and files recorded by the archiver.",
            "Delete archive — first warning", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (firstWarning != MessageBoxResult.Yes)
            return;

        var secondWarning = MessageBox.Show(this,
            $"This action cannot be undone. Delete the archive at:\n\n{destination}\n\nChoose Yes to permanently delete it.",
            "Delete archive — final confirmation", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (secondWarning != MessageBoxResult.Yes)
            return;

        DeleteButton.IsEnabled = false;
        try
        {
            _activity.Detach();
            await _deletionService.DeleteArchiveAsync(destination);
            _recovery = new ArchiveRecoverySnapshot { StatusMessage = "Archive deleted. Start a new backup when ready." };
            _recoveryChecked = true;
            _destinationNeedsInspection = false;
            BackupStatus.Text = _recovery.StatusMessage;
            ProgressText.Text = "Messages scanned: 0 · Files completed: 0";
            CurrentFileLabel.Text = "Current file: —";
            ProgressBar.Value = 0;
            await _activity.WriteAsync("Info", "Archive files and metadata were deleted from the selected destination.");
        }
        catch (Exception exception)
        {
            BackupStatus.Text = "Archive deletion did not finish.";
            await _activity.WriteAsync("Error", exception.Message, CancellationToken.None);
        }
        finally
        {
            RefreshBackupControlState();
        }
    }

    private async void FlushCacheButton_Click(object sender, RoutedEventArgs e)
    {
        if (_backupCancellation is not null)
            return;

        var destination = Path.GetFullPath(DestinationBox.Text.Trim());
        var firstWarning = MessageBox.Show(this,
            $"Flush all Telegram archive data from this destination?\n\n{destination}\n\nThis removes every file inside the archive's media folder, including untracked partial files, plus archive.db, messages.json, and index.html. Other files in the destination folder are kept.",
            "Flush cache — first warning", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (firstWarning != MessageBoxResult.Yes)
            return;

        var secondWarning = MessageBox.Show(this,
            $"This permanently clears the complete archive cache at:\n\n{destination}\n\nThis cannot be undone. Continue?",
            "Flush cache — final confirmation", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (secondWarning != MessageBoxResult.Yes)
            return;

        FlushCacheButton.IsEnabled = false;
        DeleteButton.IsEnabled = false;
        BackupStatus.Text = "Flushing archive-owned files…";
        try
        {
            _activity.Detach();
            await Task.Run(() => _deletionService.FlushArchiveCacheAsync(destination));
            _recovery = new ArchiveRecoverySnapshot { StatusMessage = "Cache flushed. Start a new backup when ready." };
            _recoveryChecked = true;
            _destinationNeedsInspection = false;
            SetupStatusText.Text = _recovery.StatusMessage;
            BackupStatus.Text = _recovery.StatusMessage;
            ProgressText.Text = "Messages scanned: 0 · Files completed: 0";
            CurrentFileLabel.Text = "Current file: —";
            ElapsedText.Text = "Elapsed: 0 sec";
            SpeedText.Text = "Internet speed: 0.00 MiB/s";
            ProgressBar.Value = 0;
            PageProgressBar.Value = 0;
            ArchiveProgressBar.Value = 0;
            await _activity.WriteAsync("Info", "All archive-owned files were flushed from the selected destination.");
        }
        catch (Exception exception)
        {
            BackupStatus.Text = "Cache flush did not finish.";
            await _activity.WriteAsync("Error", exception.Message, CancellationToken.None);
        }
        finally
        {
            RefreshBackupControlState();
        }
    }

    private void UpdateProgress(ArchiveProgress progress)
    {
        _latestProgress = progress;
        BackupStatus.Text = progress.Phase;
        ProgressText.Text = $"Messages scanned: {progress.MessagesScanned:N0}" +
                            (progress.TotalMessages is int totalMessages ? $" of ~{totalMessages:N0}" : "") +
                            $" · Files completed: {progress.FilesCompleted:N0} · Files attempted: {progress.FilesAttempted:N0}";
        CurrentFileLabel.Text = progress.CurrentFile is null ? "Current file: —" : $"Current file: {progress.CurrentFile}";
        if (progress.CurrentTotalBytes is > 0)
        {
            ProgressBar.IsIndeterminate = false;
            var fraction = Math.Clamp((double)progress.CurrentBytes / progress.CurrentTotalBytes.Value, 0, 1);
            ProgressBar.Value = fraction * ProgressBar.Maximum;
            CurrentFileLabel.Text += $"  ({ByteSizeFormatter.Format(progress.CurrentBytes)} / {ByteSizeFormatter.Format(progress.CurrentTotalBytes.Value)})";
        }
        else
        {
            ProgressBar.IsIndeterminate = true;
        }

        UpdateSpeedSample(progress);
        UpdateElapsedAndSpeed();
        UpdateRemainingEstimates(progress);
    }

    private void UpdateRemainingEstimates(ArchiveProgress progress)
    {
        if (progress.PageNumber != _lastPageNumber)
        {
            _lastPageNumber = progress.PageNumber;
            _pageStartedAt = _backupStopwatch.Elapsed;
        }

        if (progress.PageMessagesTotal > 0)
        {
            PageProgressBar.IsIndeterminate = false;
            var pageFraction = Math.Clamp((double)progress.PageMessagesProcessed / progress.PageMessagesTotal, 0, 1);
            PageProgressBar.Value = pageFraction * PageProgressBar.Maximum;
            var remainingPageMessages = Math.Max(0, progress.PageMessagesTotal - progress.PageMessagesProcessed);
            var pageSecondsPerMessage = progress.PageMessagesProcessed > 0
                ? Math.Max(0, (_backupStopwatch.Elapsed - _pageStartedAt).TotalSeconds / progress.PageMessagesProcessed)
                : progress.MessagesScanned > 0 ? _backupStopwatch.Elapsed.TotalSeconds / progress.MessagesScanned : 0;
            var pageEta = TimeSpan.FromSeconds(pageSecondsPerMessage * remainingPageMessages);
            var pageFilesLeft = Math.Max(0, progress.PageMediaFilesTotal - progress.PageMediaFilesCompleted);
            PageEtaText.Text = progress.PageMediaFilesTotal == 0
                ? $"Page {progress.PageNumber}: {progress.PageMessagesProcessed:N0}/{progress.PageMessagesTotal:N0} messages · no selected media files"
                : $"Page {progress.PageNumber}: {pageFilesLeft:N0} media files left · {FormatRemaining(pageEta)}";
        }
        else
        {
            PageProgressBar.IsIndeterminate = true;
            PageEtaText.Text = "Time remaining: calculating…";
        }

        if (progress.EstimatedTotalFiles is int estimatedFiles)
        {
            var remainingFiles = Math.Max(0, estimatedFiles - progress.FilesCompleted);
            ArchiveProgressBar.IsIndeterminate = false;
            if (estimatedFiles > 0)
                ArchiveProgressBar.Value = Math.Clamp((double)progress.FilesCompleted / estimatedFiles, 0, 1) * ArchiveProgressBar.Maximum;
            else if (progress.TotalMessages is int knownMessages && knownMessages > 0)
                ArchiveProgressBar.Value = Math.Clamp((double)progress.MessagesScanned / knownMessages, 0, 1) * ArchiveProgressBar.Maximum;
            else
                ArchiveProgressBar.Value = ArchiveProgressBar.Maximum;

            if (remainingFiles == 0)
                ArchiveEtaText.Text = $"~{estimatedFiles:N0} media files · no files remaining";
            else if (progress.FilesAttempted > 0)
            {
                var secondsPerFile = _backupStopwatch.Elapsed.TotalSeconds / progress.FilesAttempted;
                ArchiveEtaText.Text = $"~{estimatedFiles:N0} media files · {remainingFiles:N0} left · {FormatRemaining(TimeSpan.FromSeconds(secondsPerFile * remainingFiles))}";
            }
            else
                ArchiveEtaText.Text = $"Estimating about {estimatedFiles:N0} media files · time remaining: calculating…";
        }
        else
        {
            ArchiveProgressBar.IsIndeterminate = progress.TotalMessages is null;
            if (progress.TotalMessages is int messageTotal && messageTotal > 0)
                ArchiveProgressBar.Value = Math.Clamp((double)progress.MessagesScanned / messageTotal, 0, 1) * ArchiveProgressBar.Maximum;
            ArchiveEtaText.Text = "Time remaining: calculating media estimate…";
        }
    }

    private void UpdateSpeedSample(ArchiveProgress progress)
    {
        if (progress.CurrentFile is null)
            return;

        var elapsed = _backupStopwatch.Elapsed;
        if (!_hasSpeedBaseline || !string.Equals(_lastProgressFile, progress.CurrentFile, StringComparison.Ordinal) || progress.CurrentBytes < _lastCurrentBytes)
        {
            _speedBytes += Math.Max(0, progress.CurrentBytes);
            _hasSpeedBaseline = true;
        }
        else
        {
            _speedBytes += Math.Max(0, progress.CurrentBytes - _lastCurrentBytes);
        }

        _lastProgressFile = progress.CurrentFile;
        _lastCurrentBytes = progress.CurrentBytes;
        _speedSamples.Enqueue((elapsed, _speedBytes));
        var cutoff = elapsed - TimeSpan.FromSeconds(10);
        while (_speedSamples.Count > 1 && _speedSamples.Peek().Elapsed < cutoff)
            _speedSamples.Dequeue();
    }

    private void UpdateElapsedAndSpeed()
    {
        var elapsed = _backupStopwatch.Elapsed;
        ElapsedText.Text = $"Elapsed: {FormatElapsed(elapsed)}";
        var cutoff = elapsed - TimeSpan.FromSeconds(10);
        while (_speedSamples.Count > 1 && _speedSamples.Peek().Elapsed < cutoff)
            _speedSamples.Dequeue();
        if (_speedSamples.Count < 2)
        {
            SpeedText.Text = "Internet speed: 0.00 MiB/s";
            return;
        }

        var first = _speedSamples.Peek();
        var last = _speedSamples.Last();
        var seconds = (last.Elapsed - first.Elapsed).TotalSeconds;
        var mebibytesPerSecond = seconds > 0 ? (last.Bytes - first.Bytes) / seconds / (1024d * 1024d) : 0;
        SpeedText.Text = $"Internet speed: {Math.Max(0, mebibytesPerSecond):0.00} MiB/s";
    }

    private void ProgressTimer_Tick(object? sender, EventArgs e)
    {
        UpdateElapsedAndSpeed();
        if (_latestProgress is not null)
            UpdateRemainingEstimates(_latestProgress);
    }

    private static string FormatElapsed(TimeSpan elapsed) => elapsed.TotalDays >= 1
        ? $"{(int)elapsed.TotalDays}d {elapsed:hh\\:mm\\:ss}"
        : elapsed.TotalHours >= 1 ? elapsed.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
        : elapsed.ToString(@"m\:ss", CultureInfo.InvariantCulture);

    private static string FormatRemaining(TimeSpan remaining)
    {
        if (remaining <= TimeSpan.Zero)
            return "0 min remaining";
        if (remaining.TotalDays >= 1)
        {
            var days = (int)Math.Ceiling(remaining.TotalDays);
            return days == 1 ? "1 day remaining" : $"{days} days remaining";
        }
        if (remaining.TotalHours >= 1)
            return $"{(int)remaining.TotalHours} hr {remaining.Minutes} min remaining";
        if (remaining.TotalMinutes >= 1)
            return $"{Math.Ceiling(remaining.TotalMinutes):0} min remaining";
        return $"{Math.Max(1, Math.Ceiling(remaining.TotalSeconds)):0} sec remaining";
    }

    private void SetBackupButtonState(bool running, bool paused)
    {
        PauseButton.IsEnabled = running && !paused;
        ResumeButton.IsEnabled = running && paused;
        StopButton.IsEnabled = running;
        ForceEndButton.IsEnabled = running;
        ExportButton.IsEnabled = !running;
        RefreshBackupControlState();
    }

    private void RefreshBackupControlState()
    {
        var running = _backupCancellation is not null;
        var locked = running || _recovery.SettingsLocked;
        ApiIdBox.IsEnabled = !locked;
        ApiHashBox.IsEnabled = !locked;
        PhoneBox.IsEnabled = !locked;
        DestinationBox.IsEnabled = !locked;
        BrowseButton.IsEnabled = !locked;
        foreach (var checkBox in GetCategoryCheckBoxes())
            checkBox.IsEnabled = !locked;

        StartButton.Content = _recovery.CanResume ? "Resume backup" : _recovery.HasStarted ? "Start again" : "Start backup";
        StartButton.IsEnabled = _recoveryChecked && !running && _session.IsAuthenticated;
        LoginButton.IsEnabled = !running && !_session.IsAuthenticated;
        StopButton.IsEnabled = running || (!running && _recovery.SettingsLocked);
        StopInterruptedButton.Visibility = !running && _recovery.SettingsLocked ? Visibility.Visible : Visibility.Collapsed;
        StopInterruptedButton.IsEnabled = !running && _recovery.SettingsLocked;
        ForceEndButton.IsEnabled = running;
        ExportButton.IsEnabled = !running && _recovery.HasArchiveData;
        DeleteButton.IsEnabled = !running && _recovery.HasArchiveData;
        FlushCacheButton.IsEnabled = !running && _recovery.HasArchiveData;
        PreviousStepButton.IsEnabled = _wizardStep > 0 && !running;
        NextStepButton.IsEnabled = !running && (_wizardStep == 0
            ? _session.IsAuthenticated
            : _wizardStep == 1 && _recoveryChecked && !string.IsNullOrWhiteSpace(DestinationBox.Text) && GetSelectedCategoryCount() > 0);
        NextStepButton.Visibility = _wizardStep < 2 ? Visibility.Visible : Visibility.Collapsed;
    }

    private int GetSelectedCategoryCount() => GetCategoryCheckBoxes().Count(checkBox => checkBox.IsChecked == true);

    private void SetWizardStep(int step)
    {
        _wizardStep = Math.Clamp(step, 0, 2);
        ConnectPage.Visibility = _wizardStep == 0 ? Visibility.Visible : Visibility.Collapsed;
        SetupPage.Visibility = _wizardStep == 1 ? Visibility.Visible : Visibility.Collapsed;
        BackupPage.Visibility = _wizardStep == 2 ? Visibility.Visible : Visibility.Collapsed;
        PreviousStepButton.IsEnabled = _wizardStep > 0 && _backupCancellation is null;
        StepStatusLabel.Text = $"Step {_wizardStep + 1} of 3";
        NextStepButton.Content = _wizardStep == 0 ? "Choose archive options" : "Review and back up";
        UpdateStepCard(Step1Card, Step1Text, _wizardStep == 0, _wizardStep > 0);
        UpdateStepCard(Step2Card, Step2Text, _wizardStep == 1, _wizardStep > 1);
        UpdateStepCard(Step3Card, Step3Text, _wizardStep == 2, false);
        RefreshBackupControlState();
    }

    private static void UpdateStepCard(Border card, TextBlock text, bool active, bool complete)
    {
        if (active)
        {
            card.Background = Application.Current.Resources["AccentBrush"] as System.Windows.Media.Brush;
            text.Foreground = System.Windows.Media.Brushes.White;
        }
        else
        {
            card.Background = Application.Current.Resources["CardBackgroundBrush"] as System.Windows.Media.Brush;
            text.Foreground = complete
                ? Application.Current.Resources["AccentBrush"] as System.Windows.Media.Brush
                : Application.Current.Resources["TextMutedBrush"] as System.Windows.Media.Brush;
        }
    }

    private void NextStepButton_Click(object sender, RoutedEventArgs e) => SetWizardStep(_wizardStep + 1);
    private void PreviousStepButton_Click(object sender, RoutedEventArgs e) => SetWizardStep(_wizardStep - 1);

    private void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ThemeCombo.SelectedItem is not ComboBoxItem item)
            return;
        _appearanceMode = item.Content?.ToString() is "Light" or "Dark" ? item.Content.ToString()! : "System";
        _themeService.Apply(_appearanceMode);
        if (_preferencesReady)
        {
            SavePreferences();
            SetWizardStep(_wizardStep);
        }
    }

    private void ThemeService_SystemThemeChanged(object? sender, EventArgs e)
    {
        if (_appearanceMode != "System" || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;
        if (Dispatcher.CheckAccess())
        {
            _themeService.Apply(_appearanceMode);
            SetWizardStep(_wizardStep);
        }
        else
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                _themeService.Apply(_appearanceMode);
                SetWizardStep(_wizardStep);
            }));
    }

    private CheckBox[] GetCategoryCheckBoxes() =>
        [PhotoCheck, VideoCheck, DocumentCheck, AudioCheck, VoiceCheck, GifCheck, StickerCheck, OtherCheck];

    private void DestinationBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_preferencesReady)
            return;
        SavePreferences();
        _destinationNeedsInspection = true;
        _recoveryChecked = false;
        _recovery = new ArchiveRecoverySnapshot();
        RefreshBackupControlState();
    }

    private async void DestinationBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_destinationNeedsInspection && !_recovery.SettingsLocked && _backupCancellation is null)
            await RefreshRecoveryStateAsync();
    }

    private void Category_Changed(object sender, RoutedEventArgs e)
    {
        if (_preferencesReady)
            SavePreferences();
    }

    private void SavePreferences()
    {
        if (!_preferencesReady)
            return;
        try
        {
            _preferencesStore.Save(new UserPreferences
            {
                DestinationFolder = DestinationBox.Text.Trim(),
                AppearanceMode = _appearanceMode,
                SelectedCategories = GetCategoryCheckBoxes()
                    .Where(checkBox => checkBox.IsChecked == true)
                    .Select(checkBox => checkBox.Content?.ToString() ?? "")
                    .ToArray()
            });
        }
        catch (IOException)
        {
            // Preferences are convenience state; archive metadata remains in the chosen destination.
        }
        catch (UnauthorizedAccessException)
        {
            // Preferences are convenience state; archive metadata remains in the chosen destination.
        }
    }

    private async Task RefreshRecoveryStateAsync()
    {
        await _recoveryGate.WaitAsync();
        try
        {
            await RefreshRecoveryStateCoreAsync();
        }
        finally
        {
            _recoveryGate.Release();
        }
    }

    private async Task RefreshRecoveryStateCoreAsync()
    {
        var destination = DestinationBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(destination))
        {
            _recovery = new ArchiveRecoverySnapshot { StatusMessage = "Choose an archive destination folder." };
            _recoveryChecked = true;
            _destinationNeedsInspection = false;
            BackupStatus.Text = _recovery.StatusMessage;
            RefreshBackupControlState();
            return;
        }

        _recoveryChecked = false;
        BackupStatus.Text = "Checking saved files and download records…";
        RefreshBackupControlState();
        try
        {
            var inspected = await _recoveryService.InspectAsync(destination);
            if (!string.Equals(destination, DestinationBox.Text.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                _destinationNeedsInspection = true;
                return;
            }

            _recovery = inspected;
            _recoveryChecked = true;
            _destinationNeedsInspection = false;
            BackupStatus.Text = _recovery.StatusMessage;
            SetupStatusText.Text = _recovery.StatusMessage;
            ProgressText.Text = $"Files verified: {_recovery.CompletedFiles:N0} · Files to recover: {_recovery.IncompleteFiles:N0}";
            await _activity.WriteAsync("Info", _recovery.StatusMessage);
        }
        catch (Exception exception)
        {
            _recovery = new ArchiveRecoverySnapshot { StatusMessage = "The saved archive could not be checked." };
            _recoveryChecked = true;
            _destinationNeedsInspection = false;
            BackupStatus.Text = _recovery.StatusMessage;
            SetupStatusText.Text = _recovery.StatusMessage;
            await _activity.WriteAsync("Error", exception.Message, CancellationToken.None);
        }
        finally
        {
            RefreshBackupControlState();
        }
    }

    private async Task MarkInterruptedRunStoppedAsync()
    {
        try
        {
            var database = new ArchiveDatabase(Path.Combine(DestinationBox.Text.Trim(), "archive.db"));
            await database.InitializeAsync();
            var state = await database.GetBackupStateAsync();
            if (state is not null)
                await database.SaveBackupStateAsync(state with { Status = "Stopped", UpdatedUtc = DateTime.UtcNow });
            _recovery = _recovery with { SettingsLocked = false, CanResume = true, StatusMessage = "Previous backup stopped. You can change settings or resume it." };
            BackupStatus.Text = _recovery.StatusMessage;
            await _activity.WriteAsync("Warning", "Previous interrupted backup marked stopped; settings are unlocked.");
        }
        catch (Exception exception)
        {
            BackupStatus.Text = "Could not mark the interrupted backup stopped.";
            await _activity.WriteAsync("Error", exception.Message, CancellationToken.None);
        }
        finally
        {
            RefreshBackupControlState();
        }
    }

    private ArchiveCoordinator CreateCoordinator() => new(_session, _activity, _pauseGate);

    private void Activity_EntryAdded(object? sender, ActivityEntry entry)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(new Action(() => Activity_EntryAdded(sender, entry)));
            return;
        }

        ActivityEntries.Add($"{entry.CreatedUtc:HH:mm:ss} [{entry.Level}] {entry.Message}");
        if (ActivityEntries.Count > 1500)
            ActivityEntries.RemoveAt(0);
        if (ActivityEntries.Count > 0)
            ActivityList.ScrollIntoView(ActivityEntries[^1]);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_backupCancellation is not null)
        {
            e.Cancel = true;
            _closingAfterStop = true;
            _backupCancellation.Cancel();
            BackupStatus.Text = "Stopping backup before closing…";
            return;
        }

        base.OnClosing(e);
    }

    protected override async void OnClosed(EventArgs e)
    {
        _activity.EntryAdded -= Activity_EntryAdded;
        _progressTimer.Stop();
        _progressTimer.Tick -= ProgressTimer_Tick;
        _themeService.SystemThemeChanged -= ThemeService_SystemThemeChanged;
        _themeService.Dispose();
        _windowLifetime.Cancel();
        await _session.DisposeAsync();
        _windowLifetime.Dispose();
        base.OnClosed(e);
    }
}
