using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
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
    private readonly CancellationTokenSource _windowLifetime = new();
    private CancellationTokenSource? _backupCancellation;
    private bool _closingAfterStop;

    public ObservableCollection<string> ActivityEntries { get; } = [];

    public MainWindow()
    {
        InitializeComponent();
        ActivityList.ItemsSource = ActivityEntries;
        DestinationBox.Text = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "Telegram Saved Messages Archive");

        _activity.EntryAdded += Activity_EntryAdded;
        LoadSavedCredentials();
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

                var credentials = new TelegramCredentials(apiId, ApiHashBox.Password.Trim());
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
            DestinationBox.Text = dialog.FolderName;
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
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

        _backupCancellation?.Dispose();
        _backupCancellation = CancellationTokenSource.CreateLinkedTokenSource(_windowLifetime.Token);
        _pauseGate.Resume();
        SetBackupButtonState(running: true, paused: false);
        ProgressBar.IsIndeterminate = false;
        ProgressBar.Value = 0;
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
            SetBackupButtonState(running: false, paused: false);
            ProgressBar.IsIndeterminate = false;
            _backupCancellation?.Dispose();
            _backupCancellation = null;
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
        BackupStatus.Text = "Stopping after the current request…";
        _backupCancellation?.Cancel();
        await _activity.WriteAsync("Warning", "Stop requested.");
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

    private void UpdateProgress(ArchiveProgress progress)
    {
        BackupStatus.Text = progress.Phase;
        ProgressText.Text = $"Messages scanned: {progress.MessagesScanned:N0} · Files completed: {progress.FilesCompleted:N0} · Files attempted: {progress.FilesAttempted:N0}";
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
    }

    private void SetBackupButtonState(bool running, bool paused)
    {
        StartButton.IsEnabled = !running;
        PauseButton.IsEnabled = running && !paused;
        ResumeButton.IsEnabled = running && paused;
        StopButton.IsEnabled = running;
        ExportButton.IsEnabled = !running;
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
        _windowLifetime.Cancel();
        await _session.DisposeAsync();
        _windowLifetime.Dispose();
        base.OnClosed(e);
    }
}
