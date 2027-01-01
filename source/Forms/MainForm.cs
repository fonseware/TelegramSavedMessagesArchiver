using System.Diagnostics;
using TelegramSavedMessagesArchiver.Helpers;
using TelegramSavedMessagesArchiver.Models;
using TelegramSavedMessagesArchiver.Services;

namespace TelegramSavedMessagesArchiver.Forms;

public sealed class MainForm : Form
{
    private static readonly string[] Categories = ["Photo", "Video", "Document", "Audio", "Voice", "GIF", "Sticker", "Other"];
    private readonly CredentialStore _credentialStore = new();
    private readonly TelegramSessionService _session = new();
    private readonly ActivityLogService _activity = new();
    private readonly AsyncPauseGate _pauseGate = new();
    private readonly TextBox _apiIdBox = new();
    private readonly TextBox _apiHashBox = new();
    private readonly TextBox _phoneBox = new();
    private readonly TextBox _answerBox = new();
    private readonly Label _answerLabel = new();
    private readonly Label _accountStatus = new();
    private readonly Label _loginStatus = new();
    private readonly Panel _answerPanel = new();
    private Panel? _loginCard;
    private readonly Button _loginButton = new();
    private readonly TextBox _destinationBox = new();
    private readonly CheckBox[] _categoryChecks = new CheckBox[Categories.Length];
    private readonly Label _backupStatus = new();
    private readonly Label _currentFileLabel = new();
    private readonly Label _progressText = new();
    private readonly ProgressBar _progressBar = new();
    private readonly ListBox _activityList = new();
    private readonly Button _startButton = new();
    private readonly Button _pauseButton = new();
    private readonly Button _resumeButton = new();
    private readonly Button _stopButton = new();
    private readonly Button _exportButton = new();
    private CancellationTokenSource? _backupCancellation;
    private bool _closingAfterStop;

    public MainForm()
    {
        Text = "Telegram Saved Messages Archiver";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(1000, 720);
        Size = new Size(1180, 820);
        BackColor = Color.FromArgb(244, 247, 250);
        Font = new Font("Segoe UI", 9.5F);
        _activity.EntryAdded += Activity_EntryAdded;
        BuildInterface();
        Shown += (_, _) =>
        {
            var split = Controls.OfType<TableLayoutPanel>().SelectMany(root => root.Controls.OfType<SplitContainer>()).FirstOrDefault();
            if (split is null || split.Width < 845)
                return;

            split.Panel1MinSize = 400;
            split.Panel2MinSize = 440;
            split.SplitterDistance = 420;
        };
        LoadSavedCredentials();
    }

    private void BuildInterface()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            Padding = new Padding(24, 16, 24, 20),
            BackColor = BackColor
        };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 82));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        Controls.Add(root);

        var header = new Panel { Dock = DockStyle.Fill, BackColor = BackColor };
        var title = new Label
        {
            Text = "Saved Messages Archive",
            Font = new Font("Segoe UI Semibold", 22F, FontStyle.Bold),
            ForeColor = Color.FromArgb(30, 43, 61),
            AutoSize = true,
            Location = new Point(0, 0)
        };
        var subtitle = new Label
        {
            Text = "A local backup of your Telegram Saved Messages, media and links.",
            Font = new Font("Segoe UI", 10F),
            ForeColor = Color.FromArgb(102, 116, 135),
            AutoSize = true,
            Location = new Point(2, 43)
        };
        header.Controls.Add(title);
        header.Controls.Add(subtitle);
        root.Controls.Add(header, 0, 0);

        var split = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Vertical,
            SplitterDistance = 420,
            FixedPanel = FixedPanel.Panel1,
            BackColor = BackColor,
            BorderStyle = BorderStyle.None
        };
        root.Controls.Add(split, 0, 1);

        var settings = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoScroll = true,
            Padding = new Padding(0, 0, 10, 0),
            BackColor = BackColor
        };
        split.Panel1.Controls.Add(settings);
        settings.Controls.Add(BuildLoginCard());
        settings.Controls.Add(BuildDestinationCard());
        settings.Controls.Add(BuildCategoriesCard());

        var dashboard = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            Padding = new Padding(10, 0, 0, 0),
            BackColor = BackColor
        };
        dashboard.RowStyles.Add(new RowStyle(SizeType.Absolute, 158));
        dashboard.RowStyles.Add(new RowStyle(SizeType.Absolute, 102));
        dashboard.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        split.Panel2.Controls.Add(dashboard);
        dashboard.Controls.Add(BuildProgressCard(), 0, 0);
        dashboard.Controls.Add(BuildControlsCard(), 0, 1);
        dashboard.Controls.Add(BuildActivityCard(), 0, 2);
    }

    private Control BuildLoginCard()
    {
        var card = CreateCard("Telegram account", 305);
        _loginCard = card;
        var body = CardBody(card);

        _accountStatus.Text = "Not connected";
        _accountStatus.ForeColor = Color.FromArgb(101, 115, 133);
        _accountStatus.Font = new Font("Segoe UI Semibold", 10F, FontStyle.Bold);
        _accountStatus.Dock = DockStyle.Top;
        _accountStatus.Height = 25;
        AddDockedTop(body, _accountStatus);

        AddTextField(body, "API ID", _apiIdBox, 42);
        _apiHashBox.UseSystemPasswordChar = true;
        AddTextField(body, "API hash", _apiHashBox, 42);
        AddTextField(body, "Phone number", _phoneBox, 42);

        _answerPanel.Dock = DockStyle.Top;
        _answerPanel.Height = 58;
        _answerPanel.Visible = false;
        _answerLabel.Dock = DockStyle.Top;
        _answerLabel.Height = 21;
        _answerLabel.ForeColor = Color.FromArgb(72, 86, 105);
        _answerBox.Dock = DockStyle.Top;
        _answerBox.Height = 30;
        StyleTextBox(_answerBox);
        _answerPanel.Controls.Add(_answerBox);
        _answerPanel.Controls.Add(_answerLabel);
        AddDockedTop(body, _answerPanel);

        ConfigurePrimaryButton(_loginButton, "Connect Telegram");
        _loginButton.Dock = DockStyle.Top;
        _loginButton.Height = 36;
        _loginButton.Click += LoginButton_Click;
        AddDockedTop(body, _loginButton);

        _loginStatus.Dock = DockStyle.Top;
        _loginStatus.Height = 34;
        _loginStatus.ForeColor = Color.FromArgb(109, 122, 140);
        _loginStatus.Font = new Font("Segoe UI", 8.5F);
        _loginStatus.Text = "API credentials are encrypted for this Windows user. Codes and passwords are not saved.";
        _loginStatus.AutoEllipsis = true;
        AddDockedTop(body, _loginStatus);

        var apiLink = new LinkLabel
        {
            Text = "Get API ID and hash from Telegram",
            Dock = DockStyle.Top,
            Height = 22,
            Font = new Font("Segoe UI", 8.5F)
        };
        apiLink.LinkClicked += (_, _) => Process.Start(new ProcessStartInfo("https://my.telegram.org/apps") { UseShellExecute = true });
        AddDockedTop(body, apiLink);
        return card;
    }

    private Control BuildDestinationCard()
    {
        var card = CreateCard("Archive destination", 112);
        var body = CardBody(card);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        var row = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 82));
        _destinationBox.Dock = DockStyle.Fill;
        StyleTextBox(_destinationBox);
        _destinationBox.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Telegram Saved Messages Archive");
        row.Controls.Add(_destinationBox, 0, 0);
        var browse = new Button { Text = "Browse…", Dock = DockStyle.Fill, FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(239, 243, 248), ForeColor = Color.FromArgb(53, 69, 90) };
        browse.FlatAppearance.BorderColor = Color.FromArgb(215, 222, 231);
        browse.Click += BrowseButton_Click;
        row.Controls.Add(browse, 1, 0);
        var note = new Label { Text = "The archive database, media, JSON and HTML stay in this folder.", Dock = DockStyle.Fill, ForeColor = Color.FromArgb(114, 126, 143), Font = new Font("Segoe UI", 8F), AutoEllipsis = true };
        layout.Controls.Add(row, 0, 0);
        layout.Controls.Add(note, 0, 1);
        body.Controls.Add(layout);
        return card;
    }

    private Control BuildCategoriesCard()
    {
        var card = CreateCard("Media categories", 190);
        var body = CardBody(card);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 4, Margin = Padding.Empty };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        for (var i = 0; i < 4; i++)
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 25));
        for (var i = 0; i < Categories.Length; i++)
        {
            var check = new CheckBox
            {
                Text = Categories[i],
                Checked = true,
                AutoSize = true,
                ForeColor = Color.FromArgb(52, 66, 85),
                Margin = new Padding(2, 2, 2, 2)
            };
            _categoryChecks[i] = check;
            grid.Controls.Add(check, i % 2, i / 2);
        }
        var note = new Label { Text = "Text messages and links are always included in metadata exports.", Dock = DockStyle.Fill, ForeColor = Color.FromArgb(114, 126, 143), Font = new Font("Segoe UI", 8F), AutoEllipsis = true };
        layout.Controls.Add(grid, 0, 0);
        layout.Controls.Add(note, 0, 1);
        body.Controls.Add(layout);
        return card;
    }

    private Control BuildControlsCard()
    {
        var card = CreateCard("Backup controls", 102);
        card.Dock = DockStyle.Fill;
        var body = CardBody(card);
        var row = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 5, RowCount = 1, Padding = new Padding(0, 2, 0, 0) };
        for (var i = 0; i < 4; i++)
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 18.5F));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 26));
        row.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        ConfigurePrimaryButton(_startButton, "Start backup");
        ConfigureSecondaryButton(_pauseButton, "Pause");
        ConfigureSecondaryButton(_resumeButton, "Resume");
        ConfigureDangerButton(_stopButton, "Stop");
        ConfigureSecondaryButton(_exportButton, "Export JSON + HTML");
        _startButton.Click += StartButton_Click;
        _pauseButton.Click += PauseButton_Click;
        _resumeButton.Click += ResumeButton_Click;
        _stopButton.Click += StopButton_Click;
        _exportButton.Click += ExportButton_Click;
        _startButton.Dock = DockStyle.Fill;
        _pauseButton.Dock = DockStyle.Fill;
        _resumeButton.Dock = DockStyle.Fill;
        _stopButton.Dock = DockStyle.Fill;
        _exportButton.Dock = DockStyle.Fill;
        row.Controls.Add(_startButton, 0, 0);
        row.Controls.Add(_pauseButton, 1, 0);
        row.Controls.Add(_resumeButton, 2, 0);
        row.Controls.Add(_stopButton, 3, 0);
        row.Controls.Add(_exportButton, 4, 0);
        body.Controls.Add(row);
        SetBackupButtonState(running: false, paused: false);
        return card;
    }

    private Control BuildProgressCard()
    {
        var card = CreateCard("Backup progress", 158);
        card.Dock = DockStyle.Fill;
        var body = CardBody(card);
        _backupStatus.Text = "Ready. Connect a Telegram account to begin.";
        _backupStatus.Dock = DockStyle.Top;
        _backupStatus.Height = 28;
        _backupStatus.Font = new Font("Segoe UI Semibold", 10F, FontStyle.Bold);
        _backupStatus.ForeColor = Color.FromArgb(49, 65, 86);
        AddDockedTop(body, _backupStatus);
        _currentFileLabel.Text = "Current file: —";
        _currentFileLabel.Dock = DockStyle.Top;
        _currentFileLabel.Height = 28;
        _currentFileLabel.AutoEllipsis = true;
        _currentFileLabel.ForeColor = Color.FromArgb(90, 105, 124);
        AddDockedTop(body, _currentFileLabel);
        _progressBar.Dock = DockStyle.Top;
        _progressBar.Height = 22;
        _progressBar.Minimum = 0;
        _progressBar.Maximum = 1000;
        AddDockedTop(body, _progressBar);
        _progressText.Text = "Messages scanned: 0 · Files completed: 0";
        _progressText.Dock = DockStyle.Top;
        _progressText.Height = 26;
        _progressText.ForeColor = Color.FromArgb(109, 122, 140);
        _progressText.Font = new Font("Segoe UI", 8.5F);
        AddDockedTop(body, _progressText);
        return card;
    }

    private Control BuildActivityCard()
    {
        var card = CreateCard("Activity log", null);
        var body = CardBody(card);
        _activityList.Dock = DockStyle.Fill;
        _activityList.BorderStyle = BorderStyle.None;
        _activityList.IntegralHeight = false;
        _activityList.Font = new Font("Consolas", 8.5F);
        _activityList.ForeColor = Color.FromArgb(60, 73, 91);
        _activityList.BackColor = Color.White;
        body.Controls.Add(_activityList);
        return card;
    }

    private static Panel CreateCard(string heading, int? height)
    {
        var card = new Panel
        {
            Width = 392,
            Height = height ?? 500,
            Dock = height is null ? DockStyle.Fill : DockStyle.None,
            BackColor = Color.White,
            Margin = new Padding(0, 0, 0, 12),
            Padding = new Padding(14, 10, 14, 12)
        };
        card.Paint += (_, e) =>
        {
            using var pen = new Pen(Color.FromArgb(224, 230, 237));
            e.Graphics.DrawRectangle(pen, 0, 0, card.Width - 1, card.Height - 1);
        };
        var title = new Label
        {
            Text = heading,
            Dock = DockStyle.Top,
            Height = 28,
            ForeColor = Color.FromArgb(39, 53, 73),
            Font = new Font("Segoe UI Semibold", 10F, FontStyle.Bold)
        };
        card.Controls.Add(title);
        return card;
    }

    private static Control CardBody(Panel card)
    {
        const int titleHeight = 28;
        var body = new Panel { BackColor = Color.White };
        void LayoutBody()
        {
            body.Bounds = new Rectangle(
                card.Padding.Left,
                card.Padding.Top + titleHeight,
                Math.Max(0, card.ClientSize.Width - card.Padding.Horizontal),
                Math.Max(0, card.ClientSize.Height - card.Padding.Vertical - titleHeight));
        }

        card.Controls.Add(body);
        card.Resize += (_, _) => LayoutBody();
        LayoutBody();
        return body;
    }

    private static void AddTextField(Control parent, string label, TextBox box, int height)
    {
        var panel = new Panel { Dock = DockStyle.Top, Height = height };
        var caption = new Label { Text = label, Dock = DockStyle.Top, Height = 19, ForeColor = Color.FromArgb(72, 86, 105), Font = new Font("Segoe UI", 8.5F) };
        box.Dock = DockStyle.Top;
        box.Height = 28;
        StyleTextBox(box);
        panel.Controls.Add(box);
        panel.Controls.Add(caption);
        AddDockedTop(parent, panel);
    }

    private static void AddDockedTop(Control parent, Control child)
    {
        parent.Controls.Add(child);
        // Keep each newly added control at the front of the docking order.
        parent.Controls.SetChildIndex(child, 0);
    }

    private static void StyleTextBox(TextBox box)
    {
        box.BorderStyle = BorderStyle.FixedSingle;
        box.Font = new Font("Segoe UI", 9F);
        box.BackColor = Color.FromArgb(251, 252, 254);
        box.ForeColor = Color.FromArgb(38, 49, 66);
    }

    private static void ConfigurePrimaryButton(Button button, string text)
    {
        button.Text = text;
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderSize = 0;
        button.BackColor = Color.FromArgb(43, 120, 219);
        button.ForeColor = Color.White;
        button.Font = new Font("Segoe UI Semibold", 9F, FontStyle.Bold);
        button.Cursor = Cursors.Hand;
        button.Margin = new Padding(3, 2, 3, 2);
    }

    private static void ConfigureSecondaryButton(Button button, string text)
    {
        button.Text = text;
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderColor = Color.FromArgb(216, 223, 232);
        button.BackColor = Color.FromArgb(242, 245, 249);
        button.ForeColor = Color.FromArgb(53, 69, 90);
        button.Font = new Font("Segoe UI Semibold", 8.5F, FontStyle.Bold);
        button.Cursor = Cursors.Hand;
        button.Margin = new Padding(3, 2, 3, 2);
    }

    private static void ConfigureDangerButton(Button button, string text)
    {
        ConfigureSecondaryButton(button, text);
        button.ForeColor = Color.FromArgb(177, 53, 53);
    }

    private void LoadSavedCredentials()
    {
        try
        {
            var credentials = _credentialStore.Load();
            if (credentials is null)
                return;

            _apiIdBox.Text = credentials.ApiId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            _apiHashBox.Text = credentials.ApiHash;
            _loginStatus.Text = "Saved API credentials loaded from encrypted local storage.";
        }
        catch
        {
            _loginStatus.Text = "Saved API credentials could not be read. Enter them again to continue.";
        }
    }

    private async void LoginButton_Click(object? sender, EventArgs e)
    {
        _loginButton.Enabled = false;
        try
        {
            string? nextStep;
            if (_session.NextLoginStep is null && !_session.IsAuthenticated)
            {
                if (!int.TryParse(_apiIdBox.Text.Trim(), out var apiId))
                    throw new ArgumentException("Enter the numeric Telegram API ID.");

                var credentials = new TelegramCredentials(apiId, _apiHashBox.Text.Trim());
                _credentialStore.Save(credentials);
                nextStep = await _session.BeginLoginAsync(credentials, _phoneBox.Text.Trim());
            }
            else
            {
                nextStep = await _session.ContinueLoginAsync(_answerBox.Text);
            }

            if (nextStep is null)
            {
                _answerPanel.Visible = false;
                if (_loginCard is not null)
                    _loginCard.Height = 305;
                _answerBox.Clear();
                _loginButton.Text = "Connected";
                _accountStatus.Text = $"Connected as {_session.AccountName}";
                _accountStatus.ForeColor = Color.FromArgb(31, 133, 88);
                _loginStatus.Text = "Authentication complete. The session is reused on this device.";
                return;
            }

            _answerPanel.Visible = true;
            if (_loginCard is not null)
                _loginCard.Height = 365;
            _answerBox.Clear();
            _answerLabel.Text = nextStep switch
            {
                "verification_code" => "Verification code from Telegram",
                "password" => "Telegram two-step verification password",
                "email" => "Email address requested by Telegram",
                "email_verification_code" => "Email verification code",
                "name" => "Name requested by Telegram",
                _ => $"Telegram sign-in: {nextStep.Replace('_', ' ')}"
            };
            _answerBox.UseSystemPasswordChar = nextStep == "password";
            _loginButton.Text = "Continue sign-in";
            _accountStatus.Text = "Sign-in in progress";
            _loginStatus.Text = "Enter the requested value. Codes and passwords are used for this step only.";
            _answerBox.Focus();
        }
        catch (Exception exception)
        {
            _loginStatus.Text = exception is ArgumentException
                ? exception.Message
                : "Telegram sign-in did not complete. Check the entered value and try again.";
            _accountStatus.Text = "Not connected";
        }
        finally
        {
            _loginButton.Enabled = !_session.IsAuthenticated;
        }
    }

    private void BrowseButton_Click(object? sender, EventArgs e)
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Choose where to store the local Saved Messages archive.",
            UseDescriptionForTitle = true,
            SelectedPath = Directory.Exists(_destinationBox.Text) ? _destinationBox.Text : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            _destinationBox.Text = dialog.SelectedPath;
    }

    private async void StartButton_Click(object? sender, EventArgs e)
    {
        if (!_session.IsAuthenticated)
        {
            _backupStatus.Text = "Connect a Telegram account first.";
            return;
        }
        if (string.IsNullOrWhiteSpace(_destinationBox.Text))
        {
            _backupStatus.Text = "Choose an archive destination folder.";
            return;
        }

        var selected = _categoryChecks.Where(check => check.Checked).Select(check => check.Text).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (selected.Count == 0)
        {
            _backupStatus.Text = "Select at least one media category.";
            return;
        }

        _backupCancellation?.Dispose();
        _backupCancellation = new CancellationTokenSource();
        _pauseGate.Resume();
        SetBackupButtonState(running: true, paused: false);
        _progressBar.Style = ProgressBarStyle.Blocks;
        _progressBar.Value = 0;
        _backupStatus.Text = "Starting Saved Messages scan…";
        var coordinator = CreateCoordinator();
        var progress = new Progress<ArchiveProgress>(UpdateProgress);
        try
        {
            await coordinator.RunBackupAsync(
                new BackupOptions { DestinationFolder = _destinationBox.Text.Trim(), SelectedCategories = selected },
                progress,
                _backupCancellation.Token);
            _backupStatus.Text = "Backup finished. JSON and HTML exports are ready.";
        }
        catch (OperationCanceledException)
        {
            _backupStatus.Text = "Backup stopped. Incomplete files are saved for recovery.";
        }
        catch (Exception exception)
        {
            _backupStatus.Text = "Backup stopped because of an error.";
            await _activity.WriteAsync("Error", exception.Message, CancellationToken.None);
        }
        finally
        {
            SetBackupButtonState(running: false, paused: false);
            _progressBar.Style = ProgressBarStyle.Blocks;
            _backupCancellation?.Dispose();
            _backupCancellation = null;
            if (_closingAfterStop && !IsDisposed)
                BeginInvoke(new Action(Close));
        }
    }

    private async void PauseButton_Click(object? sender, EventArgs e)
    {
        _pauseGate.Pause();
        SetBackupButtonState(running: true, paused: true);
        _backupStatus.Text = "Paused at the next transfer chunk.";
        await _activity.WriteAsync("Info", "Backup paused.");
    }

    private async void ResumeButton_Click(object? sender, EventArgs e)
    {
        _pauseGate.Resume();
        SetBackupButtonState(running: true, paused: false);
        _backupStatus.Text = "Backup resumed.";
        await _activity.WriteAsync("Info", "Backup resumed.");
    }

    private async void StopButton_Click(object? sender, EventArgs e)
    {
        _backupStatus.Text = "Stopping after the current request…";
        _backupCancellation?.Cancel();
        await _activity.WriteAsync("Warning", "Stop requested.");
    }

    private async void ExportButton_Click(object? sender, EventArgs e)
    {
        _exportButton.Enabled = false;
        try
        {
            await CreateCoordinator().ExportAsync(_destinationBox.Text.Trim());
            _backupStatus.Text = "JSON and HTML exports are ready.";
        }
        catch (Exception exception)
        {
            _backupStatus.Text = "Export failed.";
            await _activity.WriteAsync("Error", exception.Message, CancellationToken.None);
        }
        finally
        {
            _exportButton.Enabled = true;
        }
    }

    private void UpdateProgress(ArchiveProgress progress)
    {
        _backupStatus.Text = progress.Phase;
        _progressText.Text = $"Messages scanned: {progress.MessagesScanned:N0} · Files completed: {progress.FilesCompleted:N0} · Files attempted: {progress.FilesAttempted:N0}";
        _currentFileLabel.Text = progress.CurrentFile is null ? "Current file: —" : $"Current file: {progress.CurrentFile}";
        if (progress.CurrentTotalBytes is > 0)
        {
            _progressBar.Style = ProgressBarStyle.Blocks;
            var fraction = Math.Clamp((double)progress.CurrentBytes / progress.CurrentTotalBytes.Value, 0, 1);
            _progressBar.Value = (int)Math.Round(fraction * _progressBar.Maximum);
            _currentFileLabel.Text += $"  ({ByteSizeFormatter.Format(progress.CurrentBytes)} / {ByteSizeFormatter.Format(progress.CurrentTotalBytes.Value)})";
        }
        else
        {
            _progressBar.Style = ProgressBarStyle.Marquee;
        }
    }

    private void SetBackupButtonState(bool running, bool paused)
    {
        _startButton.Enabled = !running;
        _pauseButton.Enabled = running && !paused;
        _resumeButton.Enabled = running && paused;
        _stopButton.Enabled = running;
        _exportButton.Enabled = !running;
    }

    private ArchiveCoordinator CreateCoordinator() => new(_session, _activity, _pauseGate);

    private void Activity_EntryAdded(object? sender, ActivityEntry entry)
    {
        if (IsDisposed || !IsHandleCreated)
            return;
        if (InvokeRequired)
        {
            BeginInvoke(new Action(() => Activity_EntryAdded(sender, entry)));
            return;
        }

        _activityList.Items.Add($"{entry.CreatedUtc:HH:mm:ss} [{entry.Level}] {entry.Message}");
        if (_activityList.Items.Count > 1500)
            _activityList.Items.RemoveAt(0);
        _activityList.TopIndex = _activityList.Items.Count - 1;
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_backupCancellation is not null)
        {
            e.Cancel = true;
            _closingAfterStop = true;
            _backupCancellation.Cancel();
            _backupStatus.Text = "Stopping backup before closing…";
            return;
        }
        base.OnFormClosing(e);
    }

    protected override async void OnFormClosed(FormClosedEventArgs e)
    {
        _activity.EntryAdded -= Activity_EntryAdded;
        await _session.DisposeAsync();
        base.OnFormClosed(e);
    }
}
