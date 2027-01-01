# Telegram Saved Messages Archiver

A Windows Presentation Foundation desktop app for creating a local archive of the signed-in Telegram account's Saved Messages.

## Build and run

Requirements to run: Windows and the .NET 10 Desktop Runtime. The .NET 10 SDK is required to build the project.

```powershell
dotnet restore
dotnet build -c Release
dotnet run
```

The project pins WTelegramClient 4.4.13 and Microsoft.Data.Sqlite 10.0.16. WTelegramClient is used as a personal-account MTProto client; this is not a Bot API application.

The application uses WPF device-independent units, layout rounding, and a Per-Monitor V2 DPI manifest with a Per-Monitor fallback. Windows can rescale the window when it moves between displays with different scaling settings. Settings remain vertically scrollable on smaller effective desktop sizes.

## First sign-in

Enter the API ID and API hash from [Telegram's API development tools](https://my.telegram.org/apps), then enter your phone number. The app follows WTelegramClient's `Login(...)` challenge flow for Telegram verification codes and, when needed, two-step verification or email prompts.

API credentials and the phone number are protected with Windows DPAPI for the current Windows user. WTelegramClient keeps its encrypted session under `%LOCALAPPDATA%\TelegramSavedMessagesArchiver\sessions`. The app does not send session files, archive files, or credentials to another service. Verification codes and passwords are held only for their current sign-in step and are not logged or persisted.

## Archive layout

The selected destination contains:

- `archive.db` — SQLite message metadata, download state, and activity records.
- `media\` — downloaded media, using the original document filename where Telegram provides one.
- `messages.json` — message metadata and download records.
- `index.html` — a local browsable archive with media playback where supported by the browser.

Messages and links are exported regardless of the selected media categories. Downloads run one at a time. Telegram history is read in pages of at most 100 messages. Media bytes are streamed to a temporary `.part` file in 512 KB chunks; the file is renamed after the transfer completes. The MTProto file API uses chunked `upload.getFile` requests; the Bot API's 20 MB `getFile` limit does not apply to this personal-account client.

If a transfer is interrupted, the SQLite row and `.part` file are retained for the next run. WTelegramClient's public `DownloadFileAsync` helper starts at offset zero, so the app re-reads earlier chunks and discards them while keeping the existing partial output. This preserves data correctly but may repeat network traffic after a restart.

The selected destination, media categories, and appearance mode are saved locally in `%LOCALAPPDATA%\TelegramSavedMessagesArchiver\settings.json`. The app walks through three steps: connect, choose archive options, then review and back up. The Appearance menu supports System, Light, and Dark. System follows the Windows app theme and updates when Windows changes it.

The progress page shows elapsed time, recent internet transfer speed in MiB/s, the current page of up to 100 messages, and the whole-archive estimate. Telegram's message slice reports the overall message count. The number of selected media files is estimated from the pages scanned so far, so the archive-wide progress and remaining time can move as the scan learns the media mix.

On startup, the app reads the run state and checks completed files against the Telegram-reported size, the recorded byte count, and a streamed SHA-256 digest. Missing, truncated, or changed files are marked for recovery. When the client re-reads a partial file, its existing prefix is compared byte-for-byte with Telegram before more bytes are appended.

The hash is a local integrity record; Telegram does not provide a comparable per-file digest through this download flow. File length checks and the resume prefix comparison catch incomplete transfers, while the stored digest catches local changes after the file was completed. The app does not claim to prove a file against a Telegram-provided hash.

The main backup action changes to **Resume backup** when the local database shows an interrupted or incomplete run. Account, destination, and category settings are locked while a backup is active. Stop ends it and unlocks those settings; Force End also disposes the active MTProto client connection if a request is stuck. Help describes recovery and the supported flow. Delete archive asks for two separate confirmations, then removes the database, exports, and media/partial files referenced by that database. Flush cache asks twice and removes every file in the app's `media` folder plus its database and exports, including untracked partials; unrelated files at the destination root are kept.

WTelegramClient automatically retries short flood waits (under its default 60 second threshold). The app logs and waits out longer Telegram flood waits with a cancelable delay. Requests are kept sequential; Force End closes the current client connection and does not bypass a Telegram wait or rate limit.

## Verification status

The Release build succeeded with no warnings or errors. The WPF app was launched for a visual check of the recovery state, disabled settings, and button labels. Live Telegram authentication, an actual resume, and the destructive delete/flush flows were not exercised because they require the user's account or would alter the user's archive.
