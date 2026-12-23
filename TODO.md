# TODO

[![English](https://img.shields.io/badge/Language-English-blue.svg)](TODO.md)
[![Italiano](https://img.shields.io/badge/Lingua-Italiano-green.svg)](TODO.it.md)

---

## UI, UX & Visual Polish

- [ ] **TASK-0046** [High] Privacy Mode / Anti-Snooping (Blur Mode / Screen Share Shield)
  - **Description**: Add a quick-activation privacy mode (button in title bar or `Alt+P` shortcut) that applies CSS blurring (`filter: blur(5px)`) over messages, recent sidebar previews, images/videos, and contact names.
  - **Interaction**: Blurred content is temporarily and smoothly revealed only when hovering with the mouse cursor (`:hover`).
  - **Utility**: Protects conversation confidentiality in office spaces, public places, or during screen sharing sessions (Teams, Zoom, Google Meet).
  - **Impact**: High | **Effort**: Low

- [ ] **TASK-0048** [Medium] Application Lock with PIN / Master Password (App Lock)
  - **Description**: Ability to secure HidaChat with a PIN or password on startup or after a configurable idle period (e.g., 5, 15, 30 minutes), in addition to the ability to lock the screen instantly with `Ctrl+L`.
  - **Implementation**: WPF modal overlay dimming the window and disabling WebView2 instances until the correct PIN is entered (stored as a secure hash in `settings.json`).
  - **Impact**: Medium-High | **Effort**: Medium

- [ ] **TASK-0049** [Medium] Quick Switcher & Command Palette (`Ctrl+K`)
  - **Description**: Pop-up search and quick navigation modal window (`Ctrl+K` or `Ctrl+P`) in VS Code / Ferdium style to:
    - Switch on the fly between active accounts by typing their name.
    - Open settings or switch language/theme via keyboard.
    - Quickly toggle privacy mode, translations, or reload tabs.
  - **Impact**: Medium | **Effort**: Medium

- [ ] **TASK-0097** [Low] Missing PropertyChanged notification for CanAddAccount in LoadAccountsAsync and CreateDefaultAccountAsync
  - **File**: `AccountManager.vb` (`LoadAccountsAsync`, `CreateDefaultAccountAsync` methods)
  - **Problem / Need**: Upon completion of loading from `settings.json` or default account creation, failure to promptly fire `NotifyPropertyChanged(NameOf(CanAddAccount))` could leave add-account button enabled in UI even when 3 accounts (default maximum) are already configured.
  - **Fix to Implement**: Ensure all completion paths in `LoadAccountsAsync` and `CreateDefaultAccountAsync` fire `NotifyPropertyChanged(NameOf(CanAddAccount))`, `NotifyPropertyChanged(NameOf(HasExcessAccounts))`, and `NotifyPropertyChanged(NameOf(ExcessAccountsCount))`.
  - **Acceptance Test**: Start application with 3 accounts already registered and verify "+" button is immediately disabled on startup.
  - **Priority**: P3 (Low severity) | **Impact**: Low | **Effort**: Low

- [ ] **TASK-0143** [Medium] Allow reordering account positions in the tab bar and settings
  - **Files**: `AccountManager.vb`, `MainWindow.xaml`, `MainWindow.xaml.vb`, `SettingsWindow.xaml`, `SettingsWindow.xaml.vb`, `Localization.vb`
  - **Problem / Need**: Accounts are currently displayed strictly in creation order, with no way for the user to change their position in the `MainWindow` tab strip or in the `SettingsWindow` account list.
  - **Fix to Implement**:
    - Add a `MoveAccountAsync` (or index-swap/reorder) method in `AccountManager.vb` that updates the `_accounts` collection order without disposing or reloading active WebView2 instances, and persists the updated order in `settings.json` (respecting `_loadFailed` safety guards).
    - Support reordering in `MainWindow` (`AccountsList`, e.g., drag-and-drop tabs and/or context menu Move Left / Move Right actions) and in `SettingsWindow` (`AccountsList`, e.g., Move Up / Move Down buttons or drag-and-drop).
    - Keep `MainWindow` and `SettingsWindow` synchronized when account order changes, preserving the currently active account selection.
    - Add localized labels/tooltips across all 5 dictionaries in `Localization.vb` (`en`, `it`, `fr`, `es`, `de`).
  - **Acceptance Test**: Reorder accounts from both `MainWindow` and `SettingsWindow`; verify active WebView2 sessions stay intact without reloading, the active tab remains selected, and the new order persists after restarting the application.
  - **Priority**: P2 (Medium severity) | **Impact**: Medium | **Effort**: Low-Medium

## Platform Integrations

- [ ] **TASK-0051** [High] Extension to New Web Platforms (Microsoft Teams, Slack)
  - **Description**: Extend `AppAccounts` architecture to allow users to add tabs for **Microsoft Teams** (`https://teams.microsoft.com/v2/`) or **Slack** (`https://app.slack.com/client`) with dedicated vector icons and themes. (Note: Discord integration completed and verified in TASK-0115).
  - **Impact**: High | **Effort**: Medium

- [ ] **TASK-0113** [Low] Integration and native support for Microsoft Teams chat (Teams Web)
  - **Files**: `PlatformDefinition.vb`, `AppAccounts.vb`, `SettingsWindow.xaml`, `SettingsWindow.xaml.vb`, `Scripts/notification.js`
  - **Problem / Need**: Allow users to add and manage **Microsoft Teams** accounts directly within HidaChat alongside WhatsApp, Telegram, and Discord for unified workplace communication.
  - **Specifications & Solution to Implement**:
    - **Platform Model (`PlatformDefinition.vb`)**:
      - Add `Teams` (or `MicrosoftTeams`) value to `ChatPlatform` enum.
      - Create `TeamsPlatformDefinition` class with default URL (`https://teams.microsoft.com/v2/`), distinctive indigo/purple brand color (`#505ac9` / `#6264a7`), and SVG vector path for Teams icon across tabs, popups, and badges.
    - **Isolation & Authentication (`AppAccounts.vb`)**:
      - Dedicated, isolated profile in `data/webview/` preserving Microsoft 365 / Entra ID login and corporate/personal sessions without cross-account contamination.
      - Handle SSO auth popups (`NewWindowRequested`) for seamless Microsoft OAuth login.
    - **Notifications & Unread Badges (`Scripts/notification.js`)**:
      - Intercept unread message and mention counters (monitoring page title `(N) Teams` or activity badge selectors) propagating to Windows Toast and in-app `MessagePopup`.
    - **User Interface (`SettingsWindow.xaml`)**:
      - Add "Microsoft Teams" option in account platform selection dropdown.
  - **Acceptance Test**: Add a new account selecting "Microsoft Teams" platform, log in to Teams Web, send/receive messages, and verify notification badges and popup with Teams icon appear properly.
  - **Priority**: P3 (Low severity) | **Impact**: Medium-High | **Effort**: Medium

- [ ] **TASK-0114** [Low] Integration and native support for Facebook Messenger chat (Messenger Web)
  - **Files**: `PlatformDefinition.vb`, `AppAccounts.vb`, `SettingsWindow.xaml`, `SettingsWindow.xaml.vb`, `Scripts/notification.js`
  - **Problem / Need**: Add support for **Facebook Messenger** (`https://www.messenger.com/`) as an integrated chat platform in HidaChat, allowing users to communicate via Messenger within an isolated, portable WebView2 instance.
  - **Specifications & Solution to Implement**:
    - **Platform Model (`PlatformDefinition.vb`)**:
      - Add `Messenger` value to `ChatPlatform` enum.
      - Create `MessengerPlatformDefinition` class with default URL `https://www.messenger.com/`, distinctive blue/gradient color (`#0084ff` / `#00b2ff`), and official SVG vector icon (speech bubble with lightning bolt).
    - **Isolation & Authentication (`AppAccounts.vb`)**:
      - 100% isolated WebView2 profile for sessions independent from other Meta services (e.g. WhatsApp Web).
      - Secure cookie management and persistent storage in `data/webview/`.
    - **Notifications & Unread Badges (`Scripts/notification.js`)**:
      - Continuous tracking of unread messages (mutation observer on title `(N) Messenger` or DOM badges) with bridging to system notifications and custom in-app toasts.
    - **User Interface (`SettingsWindow.xaml`)**:
      - Add "Facebook Messenger" to selectable platforms during account creation/editing.
  - **Acceptance Test**: Create a Messenger account, log in to `messenger.com`, verify message reception, unread badge increments, and proper rendering of notifications and platform avatar/logo.
  - **Priority**: P3 (Low severity) | **Impact**: Medium-High | **Effort**: Medium

## UI Modernization (Fluent Design System)

- [ ] **TASK-0136** [Low] Phase 7 Automated UI Testing: Add optional `FlaUI.UIA3` UI smoke test project
  - **Files**: `Tests/HidaChat.UiTests/` (new test project, excluded from portable release ZIP)
  - **Related to**: TASK-0130 (`docs/ui/dependencies.md`, `docs/ui/audit-report.md` — Phase 7)
  - **Problem / Need**: Currently UI verification relies on unit tests (`HidaChat.SessionTests`) and static PowerShell audits (`scripts/ui/`). Automated end-to-end desktop UI smoke tests using UI Automation (`FlaUI.UIA3`, MIT license) will catch layout, keyboard navigation, and theme-switching regressions automatically.
  - **Fix to Implement**:
    - Create a standalone `Tests/HidaChat.UiTests/HidaChat.UiTests.vbproj` referencing `FlaUI.UIA3` (MIT), strictly outside `HidaChat.vbproj` so zero extra DLLs enter the portable release package.
    - Add automated smoke tests launching `HidaChat.exe --ui-showcase`, toggling Light/Dark themes, filtering `ModernDataGrid` via `SearchBox`, opening/canceling `ConfirmDialog` via `Escape`, and verifying screenshot diff output.
  - **Acceptance Test**: Execute the `HidaChat.UiTests` suite locally on Windows; verify all automated UIA3 smoke checks pass and confirm `publish.ps1` release ZIP excludes test assemblies.
  - **Priority**: P3 (Low severity) | **Impact**: Medium | **Effort**: Medium
