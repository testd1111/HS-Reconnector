# HS-Reconnector

[**Русский**](README.ru.md) · [**Download for Windows x64 (No Install)**](https://github.com/testd1111/HS-Reconnector/releases/latest) · [**SHOW PING**](PING.md)

A portable Windows app — **no installation required, just download and run**. Reconnects you to your current Hearthstone match with a hotkey or an in-game button.

> Hearthstone Deck Tracker is ending plugin support on November 30, 2026. I made HS-Reconnector a standalone app so reconnecting can keep working independently of HDT. [HearthSim announcement](https://help.hearthsim.net/en/articles/18470784-what-s-changing-about-plugins-in-hdt)
>
> **Need to preserve HDT Battlegrounds data across reconnects** (past boards, tavern tiers, triples, plus an optional last-combat indicator)? Use the separate [**HDT-HS-Reconnector**](https://github.com/testd1111/HDT-HS-Reconnector) app. It is kept separate because it attaches companion DLLs to `HearthstoneDeckTracker.exe` (it never touches `Hearthstone.exe`).

![HS-Reconnector in English](docs/screenshots/hs-reconnector-en.png)

## Getting started

1. Download and extract the Windows x64 ZIP from [Releases](https://github.com/testd1111/HS-Reconnector/releases/latest).
2. Run `HS-Reconnector.exe` and approve the administrator prompt. Administrator access is required to reset the active game connection.
3. During a match, press **Ctrl+Alt+F10** or click the overlay button to reconnect.

Requires Windows 10 (1803+) or Windows 11, x64. The app detects Hearthstone automatically and lets you customize the global hotkey and the overlay.

**Compatibility with gaming accelerators.** HS-Reconnector may be unable to reconnect if a ping reducer or gaming accelerator redirects Hearthstone traffic through a proxy. HS-Reconnector needs to find the match-server TCP connection owned by Hearthstone. If reconnecting fails, try excluding Hearthstone from the accelerator or temporarily turning the accelerator off.

## Ping & Region

The optional in-game overlay shows match-server latency and region. Enable it under **Ping & Region**. See [how it works and how to configure it](PING.md).

![Ping and region above the reconnect button](docs/screenshots/ping-overlay.png)

[Build and test instructions](BUILD_AND_INSTALL.md)

[MIT License](LICENSE)

## Download

[![Latest release](https://img.shields.io/github/v/release/testd1111/HS-Reconnector?style=flat&label=release&color=007ec6)](https://github.com/testd1111/HS-Reconnector/releases/latest) [![Total downloads](https://img.shields.io/github/downloads/testd1111/HS-Reconnector/total?style=flat&label=downloads&color=a4a61d)](https://github.com/testd1111/HS-Reconnector/releases)

## ☕ Support development

If you find this project useful, you can support its continued development.

- **Boosty** — [boosty.to/numbereleven](https://boosty.to/numbereleven)
- **Telegram Wallet** — USDT on the TON network

![TON wallet QR code](.github/assets/TON.png)

~~~
UQCPR4mSZ_FgQ54Ng-0pHg8ZuBA3OtPQFccw9CKCyFGWBPFU
~~~

Thank you for your support!
