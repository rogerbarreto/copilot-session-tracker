# Changelog

All notable changes to Copilot Session Tracker are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/).

## [1.2.0] - Unreleased

GitHub Release will be published as **v1.2.0** after this branch is merged and the
signed release workflow runs on the self-hosted runner.

### Added

- **Incremental PR and issue reference cache** in
  `%LOCALAPPDATA%\CopilotSessionTracker\session-refs-cache.json`: extracts GitHub pull
  request and issue links from each session's `events.jsonl` while recording the last
  processed line number, byte offset, and line fingerprint so untouched sessions are
  skipped and active sessions parse only newly appended lines.
- **Expanded session search** (`SessionSearchMatcher`): matches branch names and linked
  PR/issue references in addition to session name, id, working directory, and repository.
  Supports `#1234`, `pr:1234`, `issue:1234`, `has:pr`, `has:issue`, `owner/repo#1234`,
  multi-word AND queries, and pasted GitHub PR or issue URLs.
- **Linked PR/issue display**: surfaces extracted pull request and issue references in
  the session row, row tooltip (with branch), and Peek metadata panel (with repository
  and branch).
- Unit tests covering reference extraction, incremental caching, rewrite fallback,
  incomplete trailing lines, pruning, and search query matching.

### Changed

- App and installer version bumped to **1.2.0**.

### Fixed

- Release signing now pins the code-signing certificate by thumbprint instead of
  `signtool /a`, which could pick an unrelated self-signed certificate, and verifies
  each signature after signing.

## [1.1.0] - 2026-07-24

### Added

- **Ignore working directories** in Settings: multi-line list of paths whose sessions
  are hidden from the main table.
- Path matching is case-insensitive and tolerant of separators / trailing slashes;
  sessions under a listed root are also ignored.
- Status line reports how many sessions are currently hidden by the ignore list.
- Shared filter logic in `SessionDirectoryFilter` with unit tests.
- WinUI multiline TextBox load fix so reopening Settings shows every saved path
  (`AcceptsReturn` before `Text` + `\r` line endings).

### Changed

- App and installer version bumped to **1.1.0**.
- Settings persistence now stores ignored directories alongside the terminal command
  template in `%LOCALAPPDATA%\CopilotSessionTracker\settings.json`.

## [1.0.0] - 2026-07-13

### Added

- Initial public release: WinUI 3 session browser for local GitHub Copilot CLI sessions.
- Session table (name, working directory, short id, last activity).
- Terminal launch with configurable command template.
- Peek dialog for recent conversation turns.
- Search, refresh, signed installer and portable ZIP via release pipeline.

[1.2.0]: https://github.com/rogerbarreto/copilot-session-tracker/compare/v1.1.0...HEAD
[1.1.0]: https://github.com/rogerbarreto/copilot-session-tracker/compare/v1.0.0...v1.1.0
[1.0.0]: https://github.com/rogerbarreto/copilot-session-tracker/releases/tag/v1.0.0
