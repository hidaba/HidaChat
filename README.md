# HidaChat

[![English](https://img.shields.io/badge/Language-English-blue.svg)](README.md)
[![Italiano](https://img.shields.io/badge/Lingua-Italiano-green.svg)](README.it.md)

**Portable Windows Desktop Client (.NET 9 / WPF)** featuring **Multi-Account & Multi-Platform** tab management (**WhatsApp Web**, **Telegram Web**, **Discord**, **OpenClaw**, and **Hermes Agent**), **Fluent Design Dark & Light Themes**, **Instant Background Preloading**, **Built-In Message Translation**, **Native Toast Notifications & Popups**, and **Winget / Zero-Installation Portable** deployment.

[![License: Apache-2.0](https://img.shields.io/badge/License-Apache%202.0-blue.svg)](LICENSE.txt)
[![.NET 9.0](https://img.shields.io/badge/.NET-9.0-purple.svg)](https://dotnet.microsoft.com/)
[![Winget Package](https://img.shields.io/winget/v/hidaba.HidaChat?color=0078D4&label=Winget&logo=windows)](https://github.com/microsoft/winget-pkgs/tree/master/manifests/h/hidaba/HidaChat)
[![Download Stable](https://img.shields.io/github/v/release/hidaba/HidaChat?color=green&label=Download%20Stable)](https://github.com/hidaba/HidaChat/releases/latest)
[![Download Latest Beta](https://img.shields.io/github/v/release/hidaba/HidaChat?include_prereleases&color=orange&label=Latest%20Beta)](https://github.com/hidaba/HidaChat/releases)
[![Total Downloads](https://img.shields.io/github/downloads/hidaba/HidaChat/total)](https://github.com/hidaba/HidaChat/releases)
[![Last Commit](https://img.shields.io/github/last-commit/hidaba/HidaChat)](https://github.com/hidaba/HidaChat/commits/master)
[![Build Status](https://img.shields.io/github/actions/workflow/status/hidaba/HidaChat/build.yml?branch=master)](https://github.com/hidaba/HidaChat/actions)
[![Platforms](https://img.shields.io/badge/Platforms-WhatsApp%20%7C%20Telegram%20%7C%20Discord%20%7C%20OpenClaw%20%7C%20Hermes-00a884.svg)](#-multi-account--multi-platform-whatsapp-telegram-discord-openclaw-hermes)
[![AI Agents](https://img.shields.io/badge/AI%20Agents-OpenClaw%20%26%20Hermes-FF5722.svg)](#-connecting-openclaw--hermes-agent-accounts-step-by-step-guide)
[![Tailscale Mesh](https://img.shields.io/badge/Mesh%20VPN-Tailscale%20tsnet-24292E.svg?logo=tailscale&logoColor=white)](#-connecting-openclaw--hermes-agent-accounts-step-by-step-guide)

---

## 📸 Live Demo & Preview

<p align="center">
  <img src="images/demo.gif" alt="HidaChat Live Demo" width="90%">
</p>

| **Multi-Account & Multi-Platform Interface (Fluent Dark)** | **Instant Message Translation** |
|:---:|:---:|
| ![Multi-Account Interface](images/screenshot_main.png) | ![Message Translation](images/screenshot_translation.png) |
| **Native Windows Toast & Overlay Popups** | **Fluent Dark & Light Themes** |
| ![Windows Toast Notifications](images/screenshot_toast.png) | ![Dark and Light Themes](images/screenshot_themes.png) |

<p align="center">
  <strong>Multi-Platform Bulk Sender (Excel & CSV)</strong><br><br>
  <img src="images/screenshot_bulksender.png" alt="HidaChat Bulk Sender (Excel & CSV)" width="85%">
</p>

---

## 📦 Quick Download & Installation for Windows

### Option 1: Install via Windows Package Manager (`winget`) — Recommended
Install the latest official stable release directly from PowerShell or Command Prompt (Windows 10 / 11):

```powershell
# Install HidaChat (official portable x64 package)
winget install --id hidaba.HidaChat -e

# Upgrade to the latest stable version
winget upgrade --id hidaba.HidaChat -e

# Uninstall
winget uninstall --id hidaba.HidaChat -e
```

- ⚡ **CLI command alias**: After installing via `winget`, launch HidaChat from any terminal by typing `hidachat`.
- 🔒 **Still 100% Portable**: The official Winget manifest (`hidaba.HidaChat`) distributes the SHA-256 verified portable ZIP archive (`NestedInstallerType: portable`), keeping all profiles and settings self-contained without modifying system folders.

### Option 2: Portable ZIP (Zero Installation — Local Drive, USB, or Network Share)
Choose between the **Stable Release** (tested, recommended for daily use) and the **Latest Beta** (preview of the newest features, bug fixes, and improvements):

| Channel | Version | Status | Download Link |
|---|---|:---:|:---:|
| 🟢 **Stable Release** | [![GitHub release (latest by date)](https://img.shields.io/github/v/release/hidaba/HidaChat?color=green&label=)](https://github.com/hidaba/HidaChat/releases/latest) | `Recommended` | ⬇️ **[Download Stable ZIP](https://github.com/hidaba/HidaChat/releases/latest)** |
| 🟠 **Latest Beta** | [![GitHub release (latest by date including pre-releases)](https://img.shields.io/github/v/release/hidaba/HidaChat?include_prereleases&color=orange&label=)](https://github.com/hidaba/HidaChat/releases) | `Preview` | ⬇️ **[Download Latest Beta ZIP](https://github.com/hidaba/HidaChat/releases)** |

- 📂 **Quick start**: Extract the ZIP file anywhere (Local Drive, USB Flash Drive, or Network Share) and launch `HidaChat.exe`.
- 🔄 **Automatic updates (OTA)**: HidaChat includes a built-in auto-updater with cryptographic SHA-256 verification and automatic single-ZIP safety rollback backups. You can enable or disable the Beta channel at any time in **Settings** (`Ctrl+,`).

> 🔒 **Portability & Multi-PC Lock (`data/.lock`)**: HidaChat is 100% portable (all data, profiles, and settings reside strictly within the application folder). To prevent WebView2 LevelDB profile corruption and session loss, HidaChat enforces a filesystem-level lock (`data/.lock`): concurrent execution from multiple machines or processes sharing the same directory is detected and blocked with host, user, and PID diagnostic reporting.

---

## 🌟 Why HidaChat? (Comparison)

| Feature | HidaChat | Official WhatsApp Desktop | Official Telegram Desktop | Altus (`amanharwara/altus`) |
|---|:---:|:---:|:---:|:---:|
| **Installation Options** | ✅ **Winget (`hidaba.HidaChat`) or Portable ZIP** | ✅ Installer / Store | ✅ Installer / Store | ✅ Installer |
| **Moveable Data / Portable** | ✅ **Yes (ZIP / USB / Network Share)** | ❌ No | ❌ No | ❌ No |
| **Multi-Platform in One App** | ✅ **Yes (5 Platforms: WhatsApp, Telegram, Discord, OpenClaw, Hermes)** | ❌ WhatsApp only | ❌ Telegram only | ❌ WhatsApp only |
| **AI Agent Gateway (OpenClaw & Hermes)** | ✅ **Yes (via Tailscale Mesh & Local)** | ❌ No | ❌ No | ❌ No |
| **Multi-Account Tabs** | ✅ **Yes (Isolated Profiles)** | ❌ No | ⚠️ Switcher only | ✅ Yes |
| **Bulk Sender (Excel & CSV)** | ✅ **Yes (WhatsApp & Telegram)** | ❌ No | ❌ No | ❌ No |
| **Instant Tab Preloading** | ✅ **Yes (Zero Reload Lag)** | ❌ No | ❌ No | ❌ No |
| **Integrated Translation** | ✅ **Yes (Hover + Page)** | ❌ No | ⚠️ Basic | ❌ No |
| **Native Windows Toast & Popup** | ✅ **Yes** | ✅ Yes | ✅ Yes | ✅ Yes |
| **Engine Footprint** | **WebView2 (Native Win)** | Electron | Native C++ / Qt | Electron |
| **Open Source** | ✅ **Yes (Apache-2.0)** | ❌ No | ⚠️ GPL | ✅ Yes |

---

## 🚀 Key Features

### 📊 Multi-Platform Bulk Sender (Excel & CSV Automation)
- **Import from Excel & CSV**: Directly load contact lists from `.xlsx`, `.xls`, or `.csv` files with intelligent automatic column mapping (*Phone*, *Name*, *Surname*, *Company*, *Custom Text*, *Username*).
- **WhatsApp & Telegram Support**: Automate customized sequential message sending on both **WhatsApp Web** and **Telegram Web** (`@username` or phone number resolution).
- **Dynamic Placeholders & Templates**: Compose messages using dynamic tags (`{Nome}`, `{Cognome}`, `{Azienda}`, `{Telefono}`, `{Username}`, `{Testo}`) with single-click insertion and real-time live preview.
- **Detailed Message Inspector**: Inspect multiline formatted texts, emojis, and links before sending with 1:1 fidelity.
- **Anti-Spam Delay Protection**: Configurable natural jitter delay with a strict **30-second minimum security threshold** and live countdown timer to safeguard accounts from spam flags.
- **Full Execution Controls**: Pause, Resume, Stop immediately, and monitor per-contact statuses (`Pending`, `Sending...`, `Sent ✔`, `Error ✖`, `Invalid`).

### 👥 Multi-Account & Multi-Platform (WhatsApp, Telegram, Discord, OpenClaw, Hermes)
- **5 Supported Ecosystems**: Manage simultaneous accounts across instant messaging and autonomous AI agents in distinct horizontal tabs:
  - 🟢 **WhatsApp Web**: Full web client with QR code login, real-time messaging, audio/video preview, instant message translation, portable cross-PC roaming, and bulk sender integration.
  - 🔷 **Telegram Web**: Full support for Telegram Web A, K, and Z with accurate Badging API integration (`navigator.setAppBadge`), zero phantom unread counts, and real-time alerts.
  - 🟣 **Discord Web**: Official web client (`https://discord.com/app`) with multi-account isolation, persistent session storage, invite and deep-link resolution (`discord.gg`), unread and mention badge tracking, and duplicate-free native Windows toast notifications.
  - 🟠 **OpenClaw (Autonomous AI Agent Gateway & Web UI)**: Native support for OpenClaw web UI. Connects seamlessly to local gateways (`http://127.0.0.1:18789`) or remote private tailnets via the built-in Tailscale mesh VPN daemon (`tsnetd.exe`). Uses deterministic local proxy ports (`18800+`) and persistent identity tokens so IndexedDB Ed25519 device keys remain permanent, eliminating repeated `openclaw devices approve` confirmations.
  - 🌐 **Hermes Agent (Nous Research)**: Native dashboard and web console for Hermes AI agent instances. Features automatic `Authorization: Bearer <token>` injection in WebView2, local connectivity (`http://127.0.0.1:9119`), remote Tailscale mesh tunneling (`18900+`), and dedicated Hermes cyan branding (`#00B0FF`).
- **Isolated WebView2 Profiles**: Each tab maintains its own independent cache, cookies, local storage, and login session under `data/webview/`.
- **Instant Preloading**: Accounts are preloaded in the background on startup (prioritizing the active account), allowing zero-delay, instant switching between tabs without page reloads or black screen glitches.
- **Quick Platform Selector**: Click the `+` button in the tab bar or in Settings to instantly add a WhatsApp, Telegram, Discord, OpenClaw, or Hermes tab with dedicated brand icons.
- **Background Notifications**: Even when switching tabs or using AI agent consoles, messaging tabs keep receiving real-time WebSocket messages and trigger native Windows toasts and overlay popups.

### 🌐 Integrated Translation Engine
- **Hover Button**: Hover over any incoming or outgoing message to display an instant translation button.
- **Full-Page Translation**: Translate entire chat threads with a single click.
- **Multi-Platform Support**: Fully compatible with both WhatsApp Web and Telegram Web K message DOM layouts, with structured batch alignment and multi-provider support (Google, LibreTranslate, OpenAI, Ollama).

### 🎨 Fluent Design System & Custom Window Management
- **Automatic Fluent Dark/Light Mode**: Seamless synchronization with Windows system theme or manual override (with custom CSS and dark mode injection for both WhatsApp and Telegram).
- **Taskbar-Aware Maximize**: Custom borderless window respecting the Windows taskbar across all monitors, with fluid drag-to-restore and interactive corner resize.
- **5-Language UI**: Full interface localization in **English**, **Italian**, **French**, **Spanish**, and **German**.

### 🔔 Notifications, Network Resilience & System Tray
- **Windows Toast & Overlay Popups**: Interactive toast and corner popups routing clicks straight to the originating account tab, plus quick **Do Not Disturb (Focus Mode)** and per-tab mute (`Ctrl+M`).
- **System Tray**: Minimize to notification tray with unread message badge count.
- **Network Drive & Portable Roaming**: Safe Windows shutdown hold (`WM_QUERYENDSESSION`), WhatsApp-first prioritized export, automatic DPAPI cookie cleanup across PCs, and 1-second transient network retry recovery.
- **Secure OTA Updates**: Background check and direct updates via GitHub Releases with cryptographic **SHA-256 integrity verification** and single-ZIP previous-version rollback backups.

---

## 💻 System Requirements

- **OS**: Windows 10 (version 20H1 / build 19041 or higher) or Windows 11
- **Installation**: **Windows Package Manager (`winget install --id hidaba.HidaChat -e`)** or **Zero-Installation Portable ZIP** (no setup wizard required, does not write outside the application folder)
- **Framework**: [.NET 9.0 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/9.0) (Windows Desktop x64)
- **Web Runtime**: [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/) (pre-installed on Windows 11 and modern Windows 10 builds)

---

## 🛠️ Building from Source

To compile and run the project locally:

```bash
# Clone repository
git clone https://github.com/hidaba/HidaChat.git
cd HidaChat

# Restore dependencies and build
dotnet restore
dotnet build -c Release
```

Alternatively, open `HidaChat.sln` in **Visual Studio 2022** (.NET 9 SDK installed) and press `F5`.

---

## 📖 Quick Start Guide

1. **Add Accounts**: Launch `HidaChat.exe` (or run `hidachat` if installed via `winget`). Click the `+` button on the top tab bar to choose from **WhatsApp**, **Telegram**, **Discord**, **OpenClaw**, or **Hermes Agent**.
2. **Log In & Connect**:
   - **WhatsApp**: Scan the displayed QR code using your WhatsApp mobile app (*Linked Devices*).
   - **Telegram**: Scan the QR code with your Telegram mobile app or log in via phone number / SMS code.
   - **Discord**: Log in with your Discord credentials or scan the mobile QR code. Benefit from isolated multi-account Discord sessions, voice call hibernation guard, and native Windows notifications.
   - **OpenClaw**: Enter your Gateway URL (default `http://127.0.0.1:18789` or remote Tailnet IP/hostname) and Auth Token. Enable **Tailscale Mesh Integration** if connecting over a private Tailnet without installing Tailscale on Windows. Click **Test Connection** to verify status.
   - **Hermes Agent**: Enter the Hermes URL (default `http://127.0.0.1:9119` or remote Tailnet address) and Auth Token / API Key (automatically injected as Bearer token). Enable **Tailscale Mesh Integration** if needed, and click **Test Connection**.
3. **Rename & Organize Tabs**: Right-click on any tab header and select **Rename** to customize the label, or configure accounts anytime via Settings (⚙️).
4. **Translate Messages**: Hover over any chat bubble in WhatsApp or Telegram to display the instant translation button 🌐.

### 🕹️ Title Bar Controls

| Icon | Function |
| :---: | :--- |
| 📊 | Open Excel / CSV Bulk Sender (Automated personalized messaging) |
| 🔕 | Toggle Do Not Disturb / Focus Mode (30m, 1h, 2h, 8h, or indefinite) |
| 🔊 | Mute / Unmute active account tab (`Ctrl+M`) |
| 🔗 | Copy active chat URL / link to clipboard |
| 🔄 | Reload active account WebView |
| ⓘ | About HidaChat (Version, license, portable path) |
| ⚙️ | Open Settings (Theme, Language, Accounts, Network Drives, Beta channel) |
| ✕ / — | Minimize to system tray or taskbar |

---

## 🤖 Connecting OpenClaw & Hermes Agent Accounts (Step-by-Step Guide)

HidaChat supports autonomous AI agent gateways and web consoles alongside standard instant messengers. Each AI tab runs in an isolated WebView2 environment with persistent storage, zero reload lag, and instant background preloading.

### 🟠 1. OpenClaw (Autonomous AI Agent Gateway & Web UI)

OpenClaw connects HidaChat to your local or private-cloud autonomous agent instances.

1. **Add the Account**: Click the `+` button in the top tab bar and select **OpenClaw** (or navigate to **Settings (⚙️) ➔ Accounts ➔ Add account** and choose **OpenClaw** from the platform dropdown).
2. **Server / Gateway URL**:
   - **Local instance**: Default is `http://127.0.0.1:18789`.
   - **Remote or Tailnet instance**: Enter your private Tailscale IP or node hostname (e.g., `http://100.x.y.z:18789` or `http://my-openclaw-node:18789`).
3. **Gateway Auth Token**:
   - Enter your OpenClaw gateway authentication token (configured in your `openclaw.json` or passed via command line `--token`).
4. **Tailscale Mesh Integration (Built-in `tsnet`)**:
   - **Local / LAN Connection**: Leave **"Usa nodo Tailscale integrato" / "Use built-in Tailscale node"** unchecked. HidaChat connects directly via standard HTTP loopback.
   - **Private Tailscale Mesh**: If your OpenClaw gateway resides on a remote private Tailnet and you do not have (or want) Tailscale installed on your Windows PC, check **"Usa nodo Tailscale integrato (tsnet portatile)"**.
   - **Deterministic Proxy & Device Identity**: HidaChat runs an internal companion daemon (`tsnetd.exe`) using deterministic loopback proxy ports (`18800+`). This ensures that your IndexedDB Ed25519 cryptographic device key pair remains permanently bound to the profile, completely eliminating repetitive device approval prompts (`openclaw devices approve`).
5. **Verify & Test**:
   - Click **Test Connessione** (**Test Connection**). A green status confirming connectivity and token validity will be displayed.
   - Switch to the OpenClaw tab in the main window to start interacting with your autonomous agent.

---

### 🌐 2. Hermes Agent (Nous Research)

Hermes Agent provides a responsive Web Console and Dashboard for Nous Research Hermes AI models and autonomous agent workflows.

1. **Add the Account**: Click `+` in the tab bar and select **Hermes Agent** (or in **Settings (⚙️) ➔ Accounts**, choose **Hermes Agent**).
2. **Server URL**:
   - **Local instance**: Default is `http://127.0.0.1:9119`.
   - **Remote server**: Enter the remote Tailnet or LAN host address (e.g., `http://100.x.y.z:9119`).
3. **Auth Token / API Key**:
   - Enter your Hermes API Key or access token.
   - **Automatic Bearer Token Injection**: HidaChat's WebView2 handler automatically injects the `Authorization: Bearer <token>` header into outbound HTTP requests for the target host, providing seamless single-sign-on directly into the web console.
4. **Tailscale Mesh Mode**:
   - For remote private nodes on Tailscale, check **"Usa nodo Tailscale integrato"** (operates via dedicated deterministic loopback proxy `18900+`).
5. **Test Connection**:
   - Click **Test Connessione** to confirm reachability, then switch to the Hermes tab to start chatting with your agent.

---

## 🗺️ Roadmap & Changelog

Check out [CHANGELOG.md](CHANGELOG.md) to see release history and recent updates.

---

## 🤝 Contributing & Security

- **Contributing**: Please review [CONTRIBUTING.md](CONTRIBUTING.md) before submitting pull requests.
- **Security**: For security concerns or vulnerability reporting, see [SECURITY.md](SECURITY.md).
- **Code of Conduct**: This project adheres to the [Contributor Covenant Code of Conduct](CODE_OF_CONDUCT.md).

---

## 📄 License

Distributed under the **Apache 2.0 License**. See [LICENSE.txt](LICENSE.txt) for details.

---

## 🏷️ Search Tags & Keywords

`openclaw` · `openclaw-gateway` · `hermes` · `hermes-agent` · `nous-research` · `ai-agents` · `ai-gateway` · `tailscale` · `tsnet` · `mesh-vpn` · `whatsapp-web` · `telegram-web` · `discord` · `winget` · `multi-account` · `portable-app` · `dotnet9` · `wpf` · `webview2` · `desktop-client` · `bulk-sender` · `translation` · `windows-desktop`
