# LocalLink — Universal Windows ↔ Android Ecosystem (v1.6.1)

A lightweight, **zero-telemetry** ecosystem & **DeX-style Desktop Mode** suite for **any Windows 10/11 PC and any Android 10–16 phone or tablet** over **USB, Local Wi-Fi, Phone Hotspot, or ZeroTier VPN**.

- **0 external / cloud servers** (ZeroTier is optional and user-controlled for internet access)
- **0 analytics, telemetry, crash-upload, or ad SDKs**
- **Constant-time token-authenticated pairing** (`48765` TCP HTTP/SSE, `48766` UDP discovery, `48769` UDP remote input, `48767` loopback MJPEG camera relay)

---

## Features
1. **DeX-Style Desktop Mode (USB / Wi-Fi / Hotspot / ZeroTier)** — Powered by portable `scrcpy v5.2` (`--new-display`) with a **Windows 11-style Start Menu (app icons)**, always-on **`◁ Back` / `○ Home` / `▢ Task View`** taskbar, live battery indicator, screenshot, camera shutter button, right-click desktop menu, free non-trapping mouse (`--mouse=sdk --mouse-bind=++++:bhsn`), hidden phone soft keyboard (`--keyboard=uhid`), and a low-bandwidth preset (`3 Mbps / 30 fps`) for 4G/5G/VPN.
2. **PC Remote Control (Local Wi-Fi / Hotspot / VPN — zero game controllers)** — Touchpad mouse (move, tap, drag, 2-finger scroll/right-click, speed slider), keyboard & Unicode typing, shortcuts, numpad, F1–F12, media & PowerPoint presenter remote, read-only PC file explorer, task manager, opt-in screen preview with tap-to-click, and opt-in guarded power controls.
3. **Shared Camera & Echo-Free Recording** — Direct rear/front preview, **MP4 video recording with phone mic and `--no-audio-playback` (zero speaker echo)**, **180° / 90° / 270° rotate & mirror flip**, floating always-on-top recording control bar (`REC` timer, Photo, Rotate, Flip, Switch Cam, Stop & Save), `Mirror Full Phone Camera` mode, and loopback-only MJPEG relay (`http://127.0.0.1:48767/cam.mjpg`).
4. **Two-Way SMS & Inline Notification Replies** — Read/send SMS and reply inline to reply-capable notifications (WhatsApp, Telegram, Messages, etc.).
5. **Audio Routing & Media Controls** — Stream phone audio or mic via `scrcpy` and control volume/playback wirelessly.
6. **Fast Photo & File Sharing** — Raw streaming HTTP with drag-and-drop on Windows and the Android Share Sheet.
7. **Two-Way Clipboard Sync** — Instant PC → Phone push and 1-tap Phone → PC push (notification action, Quick Settings tile, or Share Sheet).
8. **Notification Mirroring & Floating Call Alerts** — Clean monochrome vector notification icon and live connection status badge (`USB`, `Local Wi-Fi`, or `VPN`) on both apps.
9. **Automatic LAN Discovery & ZeroTier VPN Integration** — Auto-detects **ZeroTier, Tailscale, WireGuard, OpenVPN, and TUN/TAP** IPs, supports Join/Leave/Open ZeroTier, automatic **LAN → ZeroTier failover**, and single-installer bundling of the official signed `ZeroTierOne.msi` + `ZeroTierOne.apk`.
10. **Responsive UI** — Optimized for netbooks through 4K@200%/ultrawide monitors, small 320dp phones, notches/edge-to-edge Android 15–16, foldables, and tablets.

---

## Project Structure
```text
desktop/    WPF (.NET 8) Windows desktop app
android/    Pure Android SDK Java app (JDK 17 -> Java 11, API 29..36)
installer/  Single-file self-contained LocalLinkSetup.exe builder
tools/      Place portable scrcpy v5.2 (tools/scrcpy/) & optional ZeroTier installers (tools/zerotier/) here
```

> Third-party binaries (`tools/scrcpy/`, `tools/zerotier/`), build outputs, and private signing keys (`*.keystore`) are excluded from Git.

---

## Build From Source
- **Prerequisites:** .NET 8 SDK, JDK 17, Android SDK (`platforms/android-36`, `build-tools/36.0.0`), and portable `scrcpy v5.2` placed in `tools\scrcpy\`. Optionally place official `ZeroTierOne.msi` and `ZeroTierOne.apk` in `tools\zerotier\`.
- **Android APK:**
  ```powershell
  powershell -ExecutionPolicy Bypass -File android\build.ps1
  ```
- **Windows Desktop App:**
  ```powershell
  dotnet build desktop\LocalLink.Desktop.csproj -c Release
  ```
- **Standalone Installer (`LocalLinkSetup.exe`):**
  ```powershell
  powershell -ExecutionPolicy Bypass -File installer\build_installer.ps1
  ```
