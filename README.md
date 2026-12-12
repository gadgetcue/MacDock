# MacDock

A macOS-style desktop shell for Windows 11, written in C# (WinForms). It builds with the compiler that ships with Windows, so no SDK is needed.

By [@gadgetcue](https://github.com/gadgetcue) · [YouTube](https://www.youtube.com/@gadgetcue) · [Instagram](https://www.instagram.com/gadgetcue) · Telegram

See the [changelog](CHANGELOG.md) for what's new in v3.4.0.

![MacDock desktop: menu bar, Dynamic Island, widgets and Dock](docs/v3.4/mockups/desktop.jpg)

![Dock magnification](docs/v3.4/mockups/clip-magnify.gif)

All pictures and clips are real captures of v3.4 on Windows 11, shown in a MacBook mockup.

## What's new in 3.4
- **Island timer**: a ruler to set the time, a running view and a compact dial in the pill. One timer and stopwatch shared with the desktop widgets; alert tones are off by default.
- **Hover and press animation** on desktop widgets and the Dynamic Island.
- **Launchpad**: All Apps and Hidden categories, and single apps can be hidden.
- **Now Playing**: choose your music app; Play with nothing playing opens it.
- **StandBy and screensaver**: a Wallpaper style, with a home-to-lock transition.
- **Wallpapers**: time-of-day sets, aerial clips, your own download location and an optional Memory saver.
- **File Share** is faster, with list, grid and stack views and a choice of save folder.
- Fixes for uninstall prompts, Island swipes and more: see the [changelog](CHANGELOG.md).

![Hover and press animation on widgets](docs/v3.4/mockups/clip-press.gif)

## Feature tour

### Dock
Magnification, running indicators, drag to reorder, drop files on apps, folders as Fan, Grid or List, minimized-window thumbnails, position lock and a working Recycle Bin.

![Magnified Dock](docs/v3.4/mockups/dock-magnify.jpg)

### Genie minimize and maximize
Windows are drawn into their Dock thumbnail and flow back out.

![Genie minimize and restore](docs/v3.4/mockups/clip-genie.gif)

![Maximize animation](docs/v3.4/mockups/clip-maximize.gif)

### Mission Control, window previews and Stage Manager
Mission Control lays out the open windows. Hovering or clicking a Dock icon can preview its windows. Stage Manager keeps the front app centred with recent apps on the left.

![Mission Control](docs/v3.4/mockups/clip-mission.gif)

![Mission Control, still](docs/v3.4/mockups/mission-control.jpg)

<img src="docs/v3.4/mockups/settings-windows-stage.jpg" width="49%" alt="Stage Manager settings"> <img src="docs/v3.4/mockups/settings-windows-previews.jpg" width="49%" alt="Window preview settings">

### Launchpad and Spotlight
Categories, folders, renaming, hiding and uninstall, in three styles (Settings > Launchpad > Launchpad style): **Applications panel** (default), **Classic** and **Full screen**. Spotlight (Win+Space by default) searches from the keyboard.

**Applications panel**

![Launchpad](docs/v3.4/mockups/launchpad.jpg)

![Launchpad opening and closing](docs/v3.4/mockups/clip-launchpad.gif)

<img src="docs/v3.4/mockups/settings-launchpad.jpg" width="49%" alt="Launchpad settings">

### Dynamic Island
A pill at the top for media, notifications, power events, timers, clipboard history and files, with a sliding tab bar and Smart Stack cards.

![Island expanding into Now Playing and lyrics](docs/v3.4/mockups/clip-island.gif)

![Island with music player and calendar](docs/v3.4/mockups/island.jpg)

![Island clipboard tab](docs/v3.4/mockups/island-clipboard.jpg)

#### Music player (Now Playing)
Cover art, scrubber, favourite, volume, output picker, and optional lyrics from LRCLIB.

![Now Playing in the Island](docs/v3.4/mockups/island-nowplaying.jpg)

![Media card in Control Center](docs/v3.4/mockups/control-center-media.jpg)

#### Siri-style assistant
Type, or speak after clicking the microphone. It runs on your PC; an optional on-device model is downloaded only when you ask.

![Assistant answering a sum](docs/v3.4/mockups/island-siri.jpg)

### Notification banners and phone notifications
Windows notifications appear as macOS-style banners. Android (KDE Connect, or Bluetooth for calls and SMS) and iPhone (Bluetooth) notifications can show in the Island.

![A demo notification banner](docs/v3.4/mockups/notification-banner.jpg)

<img src="docs/v3.4/mockups/settings-phone.jpg" width="49%" alt="Phone notification settings">

### Control Center
Wi-Fi, Bluetooth, File Share, Focus, Night Light, mirroring, screen recording, media, display and sound.

![Control Center](docs/v3.4/mockups/control-center.jpg)

![Opening Control Center and Edit Controls](docs/v3.4/mockups/clip-control-center.gif)

#### Edit Controls (customisation)
Add, remove, resize and rearrange tiles: pick from the gallery, drag them into place, or drag a corner to resize.

![Edit Controls window](docs/v3.4/mockups/control-center-edit.jpg)

### Menu bar
Per-app menus, readouts, draggable status items, and panels for weather, world clock, calendar, sound, battery, Wi-Fi and Bluetooth.

<img src="docs/v3.4/mockups/menu-weather.jpg" width="32%" alt="Weather"> <img src="docs/v3.4/mockups/menu-worldclock.jpg" width="32%" alt="World Clock"> <img src="docs/v3.4/mockups/menu-calendar.jpg" width="32%" alt="Calendar">

<img src="docs/v3.4/mockups/menu-sound.jpg" width="32%" alt="Sound"> <img src="docs/v3.4/mockups/menu-wifi.jpg" width="32%" alt="Wi-Fi"> <img src="docs/v3.4/mockups/menu-bluetooth.jpg" width="32%" alt="Bluetooth">

<img src="docs/v3.4/mockups/menu-battery.jpg" width="32%" alt="Battery">

### Desktop widgets
Over 40 kinds in three sizes. Online widgets are off until you turn them on.

#### Customising widgets
Open the **Edit Widgets** gallery to add a widget in a chosen size, drag to move and snap, right-click to resize or remove, and drop one widget onto another to stack them.

![Edit Widgets gallery](docs/v3.4/mockups/widget-gallery.jpg)

![Widget edit mode](docs/v3.4/mockups/widget-edit.jpg)

#### Calendar widget
Click it to expand the month with your events and holidays.

![Expanded Calendar widget](docs/v3.4/mockups/widget-calendar-expanded.jpg)

### Apps
#### Activity Monitor (task manager)
CPU, memory, disk, network and GPU by process.

![Activity Monitor](docs/v3.4/mockups/app-activity-monitor.jpg)

#### Calendar
Day, week, month and year views.

![Calendar app](docs/v3.4/mockups/app-calendar.jpg)

#### Notes and Reminders
Notes with formatting, folders and sharing; Reminders with lists and dates.

<img src="docs/v3.4/mockups/app-notes.jpg" width="49%" alt="Notes"> <img src="docs/v3.4/mockups/app-reminders.jpg" width="49%" alt="Reminders">

#### Calculator, Quick Look and PC Manager
<img src="docs/v3.4/mockups/app-calculator.jpg" width="30%" alt="Calculator">

![Quick Look](docs/v3.4/mockups/app-quick-look.jpg)

![PC Manager](docs/v3.4/mockups/app-pc-manager.jpg)

#### Everything included
Activity Monitor, Quick Look, Notes, Calculator, Reminders, Calendar, PC Manager, Control Center editor, Settings, Launchpad, Stage Manager, StandBy screensaver, dictation, emoji, avatar and GIF picker, screenshots and screen recording, phone notifications, AI app shortcuts (opens an installed assistant or its web page), File Share (any browser on the same Wi-Fi), LocalSend, and image and PDF tools (Reduce File Size, Convert File).

### Screenshots and screen recording
Select an area, window or preset size; the picture appears as a floating thumbnail. The recording toolbar captures a display, window or area.

![Selecting and capturing an area](docs/v3.4/mockups/clip-screenshot.gif)

![Selection tool](docs/v3.4/mockups/screenshot-select.jpg)

![Screenshot pop-up](docs/v3.4/mockups/screenshot-popup.jpg)

![Recording toolbar](docs/v3.4/mockups/record-toolbar.jpg)

### Dictation and emoji
Voice typing recognised on your PC (Settings > Dictation), and an emoji picker with GIFs and emoji suggestions.

![Dictation bubble](docs/v3.4/mockups/dictation.jpg)

<img src="docs/v3.4/mockups/emoji.jpg" width="360" alt="Emoji picker">

### Wallpaper
Time-of-day sets, aerial videos, real photo categories and an online gallery. Downloads happen only when you ask.

![Wallpaper settings with Featured photos](docs/v3.4/mockups/settings-wallpaper-featured.jpg)

### StandBy screensaver
Two widgets side by side, full-screen clock faces, calendar, now playing, weather and photos.

![StandBy: music and calendar](docs/v3.4/mockups/standby-music-calendar.jpg)

![StandBy: date and calendar](docs/v3.4/mockups/standby-clock-calendar.jpg)

![StandBy: now playing](docs/v3.4/mockups/standby-now-playing.jpg)

## Settings
The sidebar has these pages. Open a group to see them.

Further sub-pages without a picture here: Quick Look; Dynamic Island Widgets, Alerts, Pop-ups, Gestures, Internet and Advanced; Menu Bar Clock and Account, System Status, Tools, Apps, System Readouts, Item Order and Tray Icons; Dictation Speech Engine and Advanced; Widgets Region and Internet Data; Screensaver Photos and Video; Wallpaper Aerial Videos, Credits, Auto Change and Download Location; Wi-Fi Networks, Bluetooth Devices, Hotspot, VPN and IP, Sound Devices, App Notifications, App Permissions, Start with Windows and Installed Apps.

<details>
<summary><b>MacDock</b>: General, Appearance, Icons, Profile, Advanced, About MacDock</summary>

**General**

<img src="docs/v3.4/mockups/settings-general.jpg" width="560" alt="General settings">

**Appearance**

<img src="docs/v3.4/mockups/settings-appearance.jpg" width="560" alt="Appearance settings">

**Icons**

<img src="docs/v3.4/mockups/settings-icons.jpg" width="560" alt="Icons settings">

**Profile**

<img src="docs/v3.4/mockups/settings-profile.jpg" width="560" alt="Profile settings">

**Advanced**

<img src="docs/v3.4/mockups/settings-advanced.jpg" width="560" alt="Advanced settings">

**About MacDock**

<img src="docs/v3.4/mockups/settings-about.jpg" width="560" alt="About MacDock settings">

</details>

<details>
<summary><b>Desktop & Dock</b>: Dock, Windows & Previews, MacDock Apps, Stage Manager, Minimizing, Window Previews, Launchpad, Widgets, Choose Widgets</summary>

**Dock**

<img src="docs/v3.4/mockups/settings-dock.jpg" width="560" alt="Dock settings">

**Windows & Previews**

<img src="docs/v3.4/mockups/settings-windows.jpg" width="560" alt="Windows & Previews settings">

**MacDock Apps**

<img src="docs/v3.4/mockups/settings-windows-apps.jpg" width="560" alt="MacDock Apps settings">

**Stage Manager**

<img src="docs/v3.4/mockups/settings-windows-stage.jpg" width="560" alt="Stage Manager settings">

**Minimizing**

<img src="docs/v3.4/mockups/settings-windows-minimize.jpg" width="560" alt="Minimizing settings">

**Window Previews**

<img src="docs/v3.4/mockups/settings-windows-previews.jpg" width="560" alt="Window Previews settings">

**Launchpad**

<img src="docs/v3.4/mockups/settings-launchpad.jpg" width="560" alt="Launchpad settings">

**Widgets**

<img src="docs/v3.4/mockups/settings-widgets.jpg" width="560" alt="Widgets settings">

**Choose Widgets**

<img src="docs/v3.4/mockups/settings-widgets-gallery.jpg" width="560" alt="Choose Widgets settings">

</details>

<details>
<summary><b>Wallpaper & Screensaver</b>: Wallpaper, Online Gallery, Screensaver, StandBy</summary>

**Wallpaper**

<img src="docs/v3.4/mockups/settings-wallpaper.jpg" width="560" alt="Wallpaper settings">

**Online Gallery**

<img src="docs/v3.4/mockups/settings-wallpaper-online.jpg" width="560" alt="Online Gallery settings">

**Screensaver**

<img src="docs/v3.4/mockups/settings-screensaver.jpg" width="560" alt="Screensaver settings">

**StandBy**

<img src="docs/v3.4/mockups/settings-screensaver-standby.jpg" width="560" alt="StandBy settings">

</details>

<details>
<summary><b>Menu Bar & Island</b>: Menu Bar, Controls, Control Center, Dynamic Island, Now Playing, Siri, Phone notifications</summary>

**Menu Bar**

<img src="docs/v3.4/mockups/settings-menubar.jpg" width="560" alt="Menu Bar settings">

**Controls**

<img src="docs/v3.4/mockups/settings-menubar-controls.jpg" width="560" alt="Controls settings">

**Control Center**

<img src="docs/v3.4/mockups/settings-controlcenter.jpg" width="560" alt="Control Center settings">

**Dynamic Island**

<img src="docs/v3.4/mockups/settings-island.jpg" width="560" alt="Dynamic Island settings">

**Now Playing**

<img src="docs/v3.4/mockups/settings-island-nowplaying.jpg" width="560" alt="Now Playing settings">

**Siri**

<img src="docs/v3.4/mockups/settings-island-siri.jpg" width="560" alt="Siri settings">

**Phone notifications**

<img src="docs/v3.4/mockups/settings-phone.jpg" width="560" alt="Phone notifications settings">

</details>

<details>
<summary><b>Tools</b>: Screenshots & Recording, Screen Recording, Dictation, Shortcuts & Gestures, Touchpad Gestures</summary>

**Screenshots & Recording**

<img src="docs/v3.4/mockups/settings-capture.jpg" width="560" alt="Screenshots & Recording settings">

**Screen Recording**

<img src="docs/v3.4/mockups/settings-capture-recording.jpg" width="560" alt="Screen Recording settings">

**Dictation**

<img src="docs/v3.4/mockups/settings-dictation.jpg" width="560" alt="Dictation settings">

**Shortcuts & Gestures**

<img src="docs/v3.4/mockups/settings-shortcuts.jpg" width="560" alt="Shortcuts & Gestures settings">

**Touchpad Gestures**

<img src="docs/v3.4/mockups/settings-touchpad.jpg" width="560" alt="Touchpad Gestures settings">

</details>

<details>
<summary><b>Windows System pages</b>: Network & Bluetooth, Devices, Notifications & Focus, Display & Sound, Personalization, Accessibility, Privacy & Security, Power & Battery, Storage & System, Keyboard, Mouse & Touchpad, Apps, Accounts, Time & Language, Windows Update, File Explorer, About This PC</summary>

**Network & Bluetooth**

<img src="docs/v3.4/mockups/settings-sys-network.jpg" width="560" alt="Network & Bluetooth settings">

**Devices**

<img src="docs/v3.4/mockups/settings-sys-devices.jpg" width="560" alt="Devices settings">

**Notifications & Focus**

<img src="docs/v3.4/mockups/settings-sys-notif.jpg" width="560" alt="Notifications & Focus settings">

**Display & Sound**

<img src="docs/v3.4/mockups/settings-sys-display.jpg" width="560" alt="Display & Sound settings">

**Personalization**

<img src="docs/v3.4/mockups/settings-sys-personal.jpg" width="560" alt="Personalization settings">

**Accessibility**

<img src="docs/v3.4/mockups/settings-sys-access.jpg" width="560" alt="Accessibility settings">

**Privacy & Security**

<img src="docs/v3.4/mockups/settings-sys-privacy.jpg" width="560" alt="Privacy & Security settings">

**Power & Battery**

<img src="docs/v3.4/mockups/settings-sys-power.jpg" width="560" alt="Power & Battery settings">

**Storage & System**

<img src="docs/v3.4/mockups/settings-sys-system.jpg" width="560" alt="Storage & System settings">

**Keyboard, Mouse & Touchpad**

<img src="docs/v3.4/mockups/settings-sys-input.jpg" width="560" alt="Keyboard, Mouse & Touchpad settings">

**Apps**

<img src="docs/v3.4/mockups/settings-sys-apps.jpg" width="560" alt="Apps settings">

**Accounts**

<img src="docs/v3.4/mockups/settings-sys-accounts.jpg" width="560" alt="Accounts settings">

**Time & Language**

<img src="docs/v3.4/mockups/settings-sys-time.jpg" width="560" alt="Time & Language settings">

**Windows Update**

<img src="docs/v3.4/mockups/settings-sys-update.jpg" width="560" alt="Windows Update settings">

**File Explorer**

<img src="docs/v3.4/mockups/settings-sys-files.jpg" width="560" alt="File Explorer settings">

**About This PC**

<img src="docs/v3.4/mockups/settings-sys-about.jpg" width="560" alt="About This PC settings">

</details>

## Installation guide
**Requirements:** Windows 11 (Windows 10 mostly works), x64, .NET Framework 4.x (already part of Windows). No admin rights and no SDK needed.

**Only one MacDock install is supported.** Installing again, or installing a newer version, replaces the existing one in `%LOCALAPPDATA%\MacDock`. Do not keep several copies or versions side by side. Install from File Explorer by double-clicking the installer; do not launch it from a sandboxed or packaged app's shell (such as a terminal inside another app), because per-user paths are redirected there and the install or restart can fail with a "path does not exist" popup.

### Single-file installer
1. Download `MacDock-Setup.exe` from the [Releases page](https://github.com/gadgetcue/MacDock/releases/latest). Optionally check its SHA256 against the release notes: `certutil -hashfile MacDock-Setup.exe SHA256`.
2. Double-click it and press **OK** on the prompt. The installer is not code-signed: if SmartScreen says "Windows protected your PC", click **More info > Run anyway**.
3. Setup stops any running MacDock, installs to `%LOCALAPPDATA%\MacDock`, adds a Start Menu shortcut and a *Settings > Apps > Installed apps* entry, sets the dock to use the integrated GPU, asks whether to start it at sign-in, and starts the dock. Start at login is off unless you say yes (or turn it on in MacDock Settings); only then is one sign-in entry added (listed in Task Manager > Startup apps). There is no scheduled task.
4. Silent install: `MacDock-Setup.exe /S`. It never turns start at login on by itself (an earlier choice is kept).
### Updating
Download the newer `MacDock-Setup.exe` and run it over the existing install; your pins and settings are kept. **Check for Updates** downloads that installer to your Downloads folder, checks its SHA-256, and runs it only if you click **Yes**.
### Start, restart, quit
- **Start / restart:** open *MacDock* from the Start Menu, or run `%LOCALAPPDATA%\MacDock\bin\MacDock.exe`.
- **Quit:** quitting from the MacDock menu restores the Windows taskbar. Closing, or force-closing, other apps never quits MacDock.
- **Taskbar stuck hidden** (MacDock was killed while it was hidden): run `MacDock.exe /restore` (or `mac-dock\restore-taskbar.bat` from the repo).

### Uninstall
- **Installed with `MacDock-Setup.exe`:** *Settings > Apps > Installed apps > MacDock > Uninstall*, or run `%LOCALAPPDATA%\MacDock\Setup.exe /uninstall` (add `/S` to skip the prompt).

Either way, the taskbar is restored, MacDock is stopped, the sign-in entry and the Start Menu shortcut are removed, and the install folder is deleted. Your pins and settings in `%APPDATA%\MacDock` are kept until you delete that folder.

## Why does Windows Defender flag MacDock?
Short version: **it is a false positive**, but it is understandable why it happens.

- **Unsigned, new, self-built.** The exe is built with the C# compiler that ships with Windows and has no code-signing certificate. Unsigned executables with few downloads have no reputation, so SmartScreen and Defender's cloud heuristics treat them cautiously.
- **It does the things a shell does.** MacDock uses global/low-level Windows hooks (keyboard, gestures), enumerates and thumbnails other apps' windows (window enumeration, DWM), applies glass effects with `SetWindowCompositionAttribute`, simulates input, hides or replaces taskbar behavior, and registers startup entries. Heuristic engines associate that combination with keyloggers and droppers, even though here it is used for the dock, menu bar and window previews.
- **What it does not do:** MacDock has no account and no analytics or telemetry code. Network features are LocalSend and iPhone Share on your local network, plus optional ones you switch on (weather, lyrics, stocks and other online widgets, the assistant's model download, icon lookup, favicons, update check).

You do not have to take our word for it:
- The source is fully open in this repo. Read it, or build it yourself: `mac-dock\build.bat` (run it from a folder path without a `#` in it).
- Check the download's SHA256 (listed in each release) and upload the file to [VirusTotal](https://www.virustotal.com/); a few engines may flag it heuristically.

**If Defender quarantined it:** Windows Security > Virus & threat protection > Protection history > select the item > Actions > **Restore** (or Allow on device). To stop it being re-flagged, add an exclusion: Virus & threat protection > Manage settings > Exclusions > Add or remove exclusions > Add an exclusion > Folder > `%LOCALAPPDATA%\MacDock`. Then run the installer again.

**Help us:** you can report the false positive to Microsoft at <https://www.microsoft.com/en-us/wdsi/filesubmission> (choose "Software developer", upload the exe). Each accepted report improves detection for everyone.
## Memory use
Since v3.0 MacDock no longer trims its working set and keeps up to 150 MB resident, so Task Manager shows more than the older figures below.

Measured on the v1.5 build on Windows 11 (1920x1080) with the dock idle: **~7-43 MB working set** (about 24 MB average over a minute; Windows trims it), **~92-103 MB private bytes**, and a **peak working set of ~140 MB** since launch (start-up and opening Launchpad). Numbers vary with how many apps you pin and which icon packs you load.
## Build from source
Requires only Windows 10/11:

```
cd mac-dock
build.bat
```

`build.bat` builds and deploys the live copy to `%LOCALAPPDATA%\MacDock\MacDock.exe` (flat folder); no exe stays in `mac-dock/`. To package the installer, run `installer\build-setup.ps1 -Exe <path to a built MacDock.exe>`. Run `restore-taskbar.bat` if the taskbar stays hidden.

## Configuration
Edit `mac-dock/dock.txt`. Lines starting with `#` are ignored; `Label | target` sets a custom name; `---` starts the right-hand section; `@hide-taskbar on|off` toggles the taskbar.
An optional macosicons.com API key goes in `dock.txt` as `@macosicons-key = YOUR_KEY` or in the `MACOSICONS_API_KEY` environment variable.

## Code signing policy
Free code signing provided by [SignPath.io](https://about.signpath.io/), certificate by [SignPath Foundation](https://signpath.org/).

Release installers are built from this repository's source by GitHub Actions (`.github/workflows/release.yml`) and signed only after a maintainer approves each signing request.

- Committers and reviewers: [@gadgetcue](https://github.com/gadgetcue)
- Approvers: [@gadgetcue](https://github.com/gadgetcue)

Privacy: MacDock does not transfer any information to other networked systems unless the user turns on a feature that needs it. See [Privacy](#privacy) for the full list.

## Privacy
MacDock has no account, analytics or telemetry. It contacts other systems only for these features: LocalSend and iPhone Share (your local network); update check (GitHub); weather and location (Open-Meteo, BigDataCloud, ipwho.is); stocks, rates, sports, news and other online widgets (Yahoo Finance, IBJA, ESPN, AMFI, CoinGecko, BBC, Google News, OpenStreetMap, Cloudflare); currency and translation (open.er-api.com, MyMemory); lyrics (LRCLIB); icons and favicons (macosicons.com, Google); wallpapers (Unsplash, Wikimedia Commons, Apple's video host); emoji GIFs (Wikimedia Commons); model downloads (GitHub, Hugging Face). Each service's own privacy policy applies to those requests.

## License
MacDock's source code is released under the [MIT License](LICENSE). Bundled third-party files keep their own licenses: Inter and Noto Color Emoji fonts (SIL Open Font License), the Tapback Memojis pack (MIT, see `mac-dock/memoji/LICENSE-Tapback-Memojis.txt`), and the app icons in `icons/` and `dark-icons/`, which belong to their respective authors.

## Credits
Fonts: Inter (SIL Open Font License). Icons in `icons/` and `dark-icons/` belong to their respective authors.

Made by **[@gadgetcue](https://github.com/gadgetcue)**. Follow for updates:
- YouTube: <https://www.youtube.com/@gadgetcue>
- Instagram: <https://www.instagram.com/gadgetcue>
- Telegram: @gadgetcue

