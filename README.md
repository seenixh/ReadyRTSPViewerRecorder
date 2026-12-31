# Ready RTSP Viewer/Recorder

A Windows desktop app that shows a live RTSP stream (IP cameras, NVRs, encoders) and records it to disk,
starting a new file at an interval you choose. A large DVR-style viewer replays any moment, and people,
vehicles and animals that move are marked on its timeline, found on your own PC. A web page lets you watch
and control it from a phone, tablet or another computer on your home network, the "Viewer only"
installation (Ready RTSP Viewer) puts the full viewer on other PCs, and the app keeps itself up to date from
this page's releases. It can also alert you on the PC or your phone when something is found, save any part of
the recordings as a clip, and keep the drive from filling up.

**Download:** the installer is on the [Releases page](https://github.com/seenixh/ReadyRTSPViewerRecorder/releases/latest).

## Screenshots

The camera pictures in the screenshots are AI-generated scenes (a back yard, a front yard and a city street),
not real camera footage. Bigfoot's visit to the bird bath is marked as a person.

![The main window: the stream address with Find cameras beside it, a live preview of a front-door camera, the recording status, and the Settings tab with Find a setting and the Recording card](docs/main-window.jpg)

![The viewer: a back-yard recording paused while Bigfoot drinks from the bird bath, its file name under the time; the activity bar covers the last 6 hours of recordings with grouped people and vehicle marks, the People, Vehicles and Animals toggles at its right, and the Activity list shows a close-up picture of each find; in the middle of the controls are the speed and the Live / Replay switch, with Replay lit up](docs/viewer.jpg)

![The web page in a browser: a city-street recording paused at a mark, the timeline with the marks, and the Activity list with a picture of each find and a button to save it as a clip](docs/web-page.jpg)

![The Detection card beside a city-street camera, with the panel widened so the list of cards shows beside them: looking for people and vehicles while recording, which kinds to mark, and the sensitivity](docs/detection.jpg)

![Choosing a close-up area: a box dragged over the far end of the street, which detection also looks at in full detail](docs/close-up.jpg)

![Ready RTSP Viewer on another PC: the Connection window with the recording PC's address, the web page's password, the update settings and the buttons to save the logs or report a problem](docs/viewer-app.png)

## Install it

Download `ReadyRTSPViewerRecorder-1.18.2-Setup.exe` from the
[Releases page](https://github.com/seenixh/ReadyRTSPViewerRecorder/releases/latest) and run it (or build it
yourself, see [Building from source](#building-from-source)). It works on 64-bit Windows 10 (1809 or later)
and Windows 11, and needs nothing else installed because the .NET runtime is included.

- **Full installation or Viewer only.** Setup's first page asks which:
  - **Full installation** records your camera, finds people and vehicles, and includes the viewer and the
    web page. Install this on the PC that records. It's the default.
  - **Viewer only (Ready RTSP Viewer)** watches the live picture and recordings of a PC that runs the full
    installation, over your home network. Nothing is recorded on that PC, and it leaves out detection and the
    web page (about 375 MB installed instead of 470 MB). See
    [Ready RTSP Viewer](#ready-rtsp-viewer-viewer-only-on-another-pc).

  To watch from a phone or tablet you don't need to install anything: use the
  [web page](#web-page-watch-and-control-from-a-browser). Running Setup again offers the same choice again
  (preselected), so you can change it later.
- **Install for me only or for all users.** "Only for me" needs no admin rights and is the default.
- **Shortcuts.** A Start-menu shortcut, plus optional desktop shortcut and "Start … when I sign in to
  Windows". Windows doesn't allow "/" in shortcut and folder names, so the full installation's are called
  "Ready RTSP Viewer-Recorder"; Viewer only's are called "Ready RTSP Viewer".
- **Upgrading from "RTSP Recorder"** (the app's earlier name): Setup replaces the old shortcuts with the new
  ones and keeps your settings, recordings and install folder.
- **FFmpeg** (full installation). If FFmpeg isn't found, a ticked option installs it with winget (needs
  internet). If that's not possible, Setup explains how to install it yourself.
- **Already running.** If Ready RTSP Viewer/Recorder is running, Setup and the uninstaller ask you to close it first.
- **Uninstall** (Settings > Apps) removes the app but keeps your settings
  (`%AppData%\RtspRecorder`) and of course your recordings.

The installer isn't code-signed, so Windows SmartScreen may show "Windows protected your PC" the first
time. Choose **More info**, then **Run anyway**.

### Silent install

To install without any windows (for example from a script), run Setup like this in PowerShell:

```powershell
.\ReadyRTSPViewerRecorder-1.18.2-Setup.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART
```

- It installs for the current user, in `%LOCALAPPDATA%\Programs\Ready RTSP Viewer-Recorder`, or upgrades an
  existing install in its folder. Add `/ALLUSERS`, in a PowerShell run as administrator, to install for all
  users in Program Files.
- **Full installation or Viewer only:** add `/INSTALLTYPE=viewer` for Viewer only, or `/INSTALLTYPE=full`.
  Without it, a new install is the full installation and an upgrade keeps the type it had.
- Only the Start-menu shortcut is made. For the desktop shortcut and starting at sign-in, add
  `'/MERGETASKS=desktopicon,startup'` (Viewer only: `'/MERGETASKS=desktopicon,viewerstartup'`). The single
  quotes are needed in PowerShell because of the comma.
- If FFmpeg isn't found and winget is available, Setup installs FFmpeg with winget as part of the silent install. To
  skip that, add `!ffmpeg` to the tasks, for example `'/MERGETASKS=desktopicon,!ffmpeg'`.
- The app isn't started afterwards.
- `/LOG="C:\Temp\setup.log"` writes a log of what Setup did.
- **Exit code:** 0 means it installed. If the app is running, a silent install stops without changing
  anything and returns 1, so exit the app first (tray icon > **Exit**). If another Setup of the app is still at
  work, it waits for that one for up to 2 minutes, then does the same.

To uninstall silently (this finds the uninstaller wherever the app was installed):

```powershell
$key = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{57770225-C9A9-49E0-9CF1-93AEF76DC05F}_is1'
$entry = Get-ItemProperty "HKCU:\$key", "HKLM:\$key" -ErrorAction SilentlyContinue | Select-Object -First 1
Start-Process -Wait $entry.UninstallString.Trim('"') '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART'
```

Like a normal uninstall, it keeps your settings and recordings. If the app is running, it stops without
removing anything.

### Updates

New versions are published on the [Releases page](https://github.com/seenixh/ReadyRTSPViewerRecorder/releases).
The **Updates** card at the bottom of [Settings](#the-settings-page) shows the version, **Check for updates** (and when it
last checked), and two switches, both on unless you turn them off:

- **Check for updates automatically:** a minute after the app starts and then about once a day. A check only asks
  GitHub for the newest release, like opening the releases page in a browser: nothing about you, the PC, the
  camera or the recordings is sent.
- **Install updates by themselves:** a new version is downloaded in the background and checked: its size, the
  SHA-256 checksum GitHub lists for it, that it's this app's installer, and that it's newer. A download that
  doesn't match is thrown away. It's installed with nothing shown when the app isn't in use: no viewer, web
  page video or message open, no check of recordings running, no other copy of the app running, and the PC not
  used for 10 minutes (straight away if the window is in the tray or minimized). **While recording, it waits
  for the night (2 to 5 AM).** If that moment doesn't come, the night rule is dropped after 3 days and the rest
  after 7. It also goes in when you exit the app (then the app isn't started again), unless another Setup of the
  app is open, such as one you started yourself: only one puts files in at a time.

After an update that went in by itself, the app comes back as it was, without taking the focus from what
you're doing. That covers recording (in a new file, after a gap of about 10 seconds), the preview, the viewer,
and the window in the tray or minimized. Settings and recordings are kept, and the Log tab says what happened.
Setup compares the installed files with the new version's (by their SHA-256) while the app is closing, and puts in
only the ones that are new or different. A version that brings a new .NET or VLC has more to put in, so its gap is
longer.

When there's a new version, the card shows what's new and these buttons:

- **Download and install** gets it, checks it and runs Setup, which shows its progress. The app then starts
  again on the Updates card.
- **Release page** opens the release on GitHub.
- **Skip this version** means it's never installed. The next version is offered as usual.

With **Install updates by themselves** off, you're told once when there's a new version (on the card and in
the Log tab, and as a notification when the app's icon is in the notification area), and nothing is downloaded until you click **Download and install**.

If an update doesn't install, the old version starts again and says so once, and the same version is tried
again a day later. Setup's log is in `%AppData%\RtspRecorder\logs\update-<version>.txt` once the app has started
again, with personal details masked like the app's own log, and it's deleted after 30 days.

- **Ready RTSP Viewer** (Viewer only) has the same card in its **Connection** window, and its logs are in
  `%AppData%\RtspRecorder\Viewer\logs`. It installs when the PC hasn't been used for 10 minutes (straight away
  if the viewer is minimized) and it's showing the live picture rather than playing a recording. It then comes
  back as it was, full screen included.
- Updating itself needs the "Only for me" install (the default). If the app was installed for all users, or
  isn't installed by Setup, the card says a new version is available, and **Get it from GitHub** opens the
  release page with the installer.
- Setup's options for updates (`/UPDATE`, `/UPDATEPID`, `/UPDATEAPP`) and a test build that doesn't touch a
  real install (`build.ps1 -TestInstaller`) are described at the top of `installer\RtspRecorder.iss`.

## Run it without installing

Start `publish\RtspRecorder.exe`. To use it on another PC, copy the whole `publish` folder. To run a copy as
[Ready RTSP Viewer](#ready-rtsp-viewer-viewer-only-on-another-pc), put a file named `viewer-only` (no
extension) next to `RtspRecorder.exe`.

Requirements:

- Windows 10 or 11, 64-bit, with the .NET 10 Desktop Runtime and the ASP.NET Core 10 Runtime (for the web page).
- FFmpeg, which does the recording. The app looks for `ffmpeg.exe` next to `RtspRecorder.exe`, on the PATH,
  and in the usual winget, Chocolatey and Scoop install folders. You can also choose it in **Settings**, on
  the **Recording** card. To install it: `winget install Gyan.FFmpeg`.

The first launch from a new folder can take around 15 seconds while Windows scans the bundled VLC
libraries. After that it starts in about a second.

## Using it

1. Enter the stream URL, for example `rtsp://192.168.1.20:554/stream1`. Credentials can go in the URL or in
   the Username and Password fields. Special characters in the password are escaped for you. If you leave out
   `rtsp://` it is added, and a doubled `rtsp://rtsp://` is fixed.
   Leave **Transport** on **Auto** unless you have a reason to change it. In Auto, recording uses TCP and
   switches to UDP when the server doesn't accept TCP. VLC's built-in RTSP server, which many Raspberry Pi
   camera setups use, accepts only UDP.
   Don't know the address? **Find cameras** beside it looks for the cameras on your network: see
   [Finding cameras](#finding-cameras) below.
2. Click **Connect** to preview the stream.
3. In **Settings** (beside the preview), on the **Recording** card, choose:
   - **Save recordings to**: the output folder.
   - **File name prefix**: files are named `prefix_YYYY-MM-DD_HH-MM-SS.ext`.
   - **Format**: MP4 (fragmented, so a file still plays if the PC crashes mid-recording), MKV, or TS.
   - **Start a new file every N seconds, minutes or hours**: the length of each file. Turn it off to record
     one continuous file.
   - **Line up new files with the clock**: for example, 15 minutes gives files that start at :00, :15, :30
     and :45.
   - **Record audio**: camera audio is converted to AAC so it fits in any container.
   - **Connect and start recording when the app opens**: for unattended use. You can also start the app
     with `RtspRecorder.exe --autostart`.

   And on the **Delete old recordings** card:
   - **Automatically delete recordings older than N days**: when on, old recordings are deleted
     automatically, without asking. The check runs when the app starts and every 30 minutes, and deletion
     is permanent (not to the Recycle Bin). Only video files this app named
     (`anything_YYYY-MM-DD_HH-MM-SS.mp4/.mkv/.ts`) directly in the recordings folder are deleted. Other
     files and sub-folders are never touched. A file's age counts from when it finished recording. This
     setting can be changed while recording.
   - **Also delete the oldest recordings when the drive has less free space than N GB** (off by default):
     whenever the drive with the recordings folder has less free space than that, the oldest recordings are
     deleted, without asking, until there's that much free again. It's checked when the app starts and every
     minute. The same files as above are deleted, and only those; the recording being made never is. Use it
     on its own or together with the age limit.
   - **Keep only activity** (off by default): see [Keep only activity](#keep-only-activity) below.
4. Click **Start recording**.

When the drive has less than 2 GB free, or less than you chose to keep free with nothing left to delete, the
free space turns red, a warning shows under it, and an alert is sent if [alerts](#alerts) are on. The web
page's Status tab shows the same.

### Finding cameras

**Find cameras** (beside the stream URL) lists the cameras on your network that speak ONVIF, as most network
cameras do, so you don't need to know a camera's stream address.

1. Choose a camera from the list. It shows the name and model the camera gives itself, and its address.
2. Type the camera's username and password and click **Show streams**. A wrong password is tried only once per
   click, as some cameras lock you out after a few.
3. Choose a stream and click **Use this camera**. Most cameras have two: a sharp one, best for recording, and
   a small one. The list shows each one's size, format and pictures per second, and whether the camera can be
   moved. The app fills in the address, username and password, and connects.

If a camera isn't in the list: check that it's on and on the same network as the PC, and that ONVIF is turned
on in the camera's own settings (some also need an ONVIF user added there). Some networks don't pass the
question on: type the camera's address under the list and click **Try it**. If Windows asks whether to allow the
app on networks, allow it on **private networks**. Cameras without ONVIF, such as many Raspberry Pi setups,
can't be found this way; type their stream address as before.

The question goes only to your own network, never to the internet. A username and password go only to the camera
you type them for, and signing in to list its streams never sends the password as plain text. While recording,
the button is off, like the address.

### Moving the camera

For a camera that can pan, tilt or zoom (through ONVIF), the app finds that out by itself when it connects, and
a button with four arrows shows up in the [viewer](#viewer-ctrlshiftv-or-ctrlshiftf-for-full-screen), on the
[web page](#web-page-watch-and-control-from-a-browser) and in the
[viewer-only app](#ready-rtsp-viewer-viewer-only-on-another-pc). For other cameras there's no button.

- The button (or P) shows the pad over the live picture: eight directions, zoom in and out, the camera's home
  position, the positions saved in the camera, and how fast it moves. Only what the camera can do is shown.
  In full screen it comes and goes with the other controls. On a phone it's under the picture.
- **Hold** a button to move, and let go to stop; a tap moves it a little.
- **Keys:** hold Alt with the arrow keys to turn it, and Alt with + or − to zoom.
- It works while you watch live. If the app, the browser or the network goes away in the middle of a press,
  the camera stops by itself within a few seconds. When two people move it at once, the newest press counts.
- **Detection:** while such a camera turns or zooms, everything in the picture moves, so nothing new is marked
  until it's still again. Something that was already marked is followed on.
- Positions are saved in the camera's own app or web page, not here.

### Keep only activity

Recording only when something moves can miss the start of it, or all of it if detection guesses wrong. So
this works the other way round: every file is still recorded whole and checked for people, vehicles and
animals as it's recorded. Once a file is finished and checked to the end, only the parts where something was
found are kept, each as a file of its own (with **N seconds before and after**, 15 by default), and the rest
is deleted, without asking. A file where nothing was found is deleted.

- It needs detection on (the Detection card), and only the kinds ticked there count. Something in an
  [area to ignore](#detection-people-and-vehicles-on-the-timeline) counts as nothing found.
- A file that's mostly activity is kept whole. So is one with less than 30 seconds without activity, since
  cutting it would save little.
- Each part keeps its marks, and is named after the time it starts, so it sits in the lists and the timeline
  where it was. The cut is a copy of the recorded video (no re-encoding), so each part starts at the
  camera's keyframe just before.
- A file that wasn't checked to the end (the app was closed while recording, or detection was off) is kept
  whole. So are files recorded before it was turned on.
- Anything detection misses is gone for good. Recording everything, with the marks to find things, is the
  safer choice, so it's off unless you turn it on.

While recording, **Next file in** on the recording card counts down to the next new file. It turns yellow
80 % of the way through the file and red at 90 %. The viewer shows the same countdown.

## The Settings page

Everything you can set is on the **Settings** tab beside the preview, in cards: **Recording**, **Delete old
recordings**, **Overlay**, **Detection**, **Alerts**, **General**, **Viewer**, **Web access**, **Performance**,
**Updates** and **Problems and logs**. Changes apply as you make them.

- **Find a setting** (Ctrl+F): type a word or two, such as *phone* or *free space*, and the settings that have
  them are listed, with the card each is on. Enter or a click goes there, and the setting lights up for a
  moment. The arrow keys go through the list, and Esc clears the search.
- **The list of cards:** when there's room, the cards and their parts are listed beside them. Click one to go
  there; the list follows as you scroll.
- **A wider panel:** drag the grab bar between the video and the panel. The video keeps enough room for its
  buttons, and the width is remembered. Double-click the bar to go back to the usual width.
- **A window of its own:** the button beside **Find a setting** moves the settings into a window of their own,
  as big as you like, and the panel offers **Show the window** and **Put them back here**. Closing that window,
  or the same button, puts them back. Its size and place are remembered, and it opens again the next time the
  app starts. It goes to the tray and comes back with the main window.

<img src="docs/settings-window.png" width="700" alt="The settings in a window of their own: Find a setting has found the settings with the word phone, and the first one, Send an alert to my phone on the Alerts card, is lit up">

## Overlay (date, time, weather and text on the video)

- **Date and time:** pick one of the two ready-made formats (`Sun 12/20/26 8:05:05 PM` or `Sun 20/12/26 14:55`),
  or make your own from its parts: weekday, month, day, year, hours (12-hour, or 24-hour as **Hours (24)**),
  minutes, seconds, AM/PM, am/pm and **New line** (what comes after it goes on the next line).
  - **Order:** drag the parts into the order you want. Or press **Start over** and click the parts one after
    another: each goes at the end.
  - **Change a part:** click it for how it's written (`1`, `01`, `Jan` or `January`; `8` or `08`; `Sun` or
    `Sunday`), ‹ and › to move it, and **Remove**.
  - **Between two parts:** the small button there shows what separates them. Click it to choose a space, a comma
    and a space, a slash, a dash (with or without spaces), a dot, a colon or nothing. To start with, a date in
    numbers gets slashes (`Mon 12/21/26`), one with the month's name reads `Mon, December 21, 2026` or
    `Mon, 21 December 2026`, and hours, minutes and seconds get colons.
  - Under the parts, an example shows the time now in your format. A format picked in an earlier version is
    carried over.
  - In recordings, am/pm in small letters can change a few seconds after noon and midnight (FFmpeg only knows
    AM/PM, so the app writes it). AM/PM changes on time.
- **Weather:** the current weather with the date and time, for example
  `11/28/2026 02:05:09 PM   41°F · Light rain · Sunset 4:21 PM`. It has the date and time's font, size, colors
  and background, and moves with it.
  - **Place:** type a town, city or postal code and press **Find**. A state or country can follow a comma
    (`Springfield, Illinois`). When several places match, the first is chosen and the others are in a list.
  - **Where:** right or left of the time, or on its own line below or above the date and time.
  - **Weather (from [Open-Meteo](https://open-meteo.com/), free, no account):** temperature, conditions
    (Clear, Partly cloudy, Fog, Light rain, Snow, Thunderstorm…), feels like, humidity, wind speed, wind
    direction, wind gusts, cloud cover, precipitation, rain, showers and snowfall (each over the last 15
    minutes), pressure at sea level, surface pressure, and day or night. It's the weather for the place,
    updated every 15 minutes, not measured at the camera. Without an update for over an hour (no internet),
    it goes off the picture rather than stay there out of date.
  - **Temperature and humidity from your own sensors (MQTT, such as Home Assistant's):** tick **My temperature**,
    **My humidity** or both, and your sensor's value is shown instead of Open-Meteo's, on the live picture and in
    recordings. It changes as soon as the sensor sends a new one.
    - Type the address of the MQTT broker (with Home Assistant's Mosquitto broker, that's Home Assistant's own
      address, e.g. `homeassistant.local`), and the user name and password for it. The password is stored
      encrypted for your Windows account. **Secure connection (TLS)** is for a broker that's set up for it,
      with a certificate this PC trusts.
    - The **Port** is MQTT's own, usually 1883. Home Assistant's 8123 is its web page, which has no MQTT: if you
      type it, the app fills in 1883 instead.
    - **Find my sensors** lists the temperatures and humidities on the broker with what they say now; choose
      yours. It finds devices that announce themselves to Home Assistant (Zigbee2MQTT, ESPHome and others), and
      other messages with a temperature or humidity in them (Tasmota, for example).
    - Or type the **topic** yourself. If its messages have several values, such as
      `{"temperature": 41.2, "humidity": 60}`, type the **Value's name** (`temperature`; one inside another is
      `outside.temperature`). The two can be on the same topic or on different ones. **The sensor sends** is the
      temperature's unit there; the unit shown is set under **Units**.
    - The reading has to be on MQTT. Home Assistant doesn't put its other sensors there by itself; its
      [MQTT Statestream](https://www.home-assistant.io/integrations/mqtt_statestream/) can.
    - When a sensor sends nothing for over an hour (75 minutes), its value isn't shown any more. Open-Meteo's is
      shown then, or none, as you choose.
    - Your own sensors need no place and no internet. The app only listens: it never sends anything to them.
  - **Temperature and humidity your way:** the humidity is always right after the temperature. **Text before
    temperature** and **Text before humidity** put your own words before them (`Outside 41°F · Humidity 60%`);
    empty, it's just the value (`41°F · 60%`). **Decimal** shows 41.2°F instead of 41°F (Feels like too), or 60.4%
    instead of 60%, each on its own. Open-Meteo's humidity only comes in whole numbers.
  - **Sun (worked out on this PC from the place, no internet needed):** the light now (Night, Astronomical
    dawn, Nautical dawn, Civil dawn, Day, Civil twilight, Nautical twilight, Astronomical twilight), when
    each starts today (astronomical, nautical and civil dawn, sunrise, sunset, nautical and astronomical
    twilight, and night), and the daylight length. The times are in this PC's time zone and within a minute
    of published times. A time the sun doesn't reach that day (far north or south) is left out.
  - **Units:** °C or °F; km/h, m/s, mph or knots; mm (snow in cm) or inches; hPa or inHg. They start as
    used where the PC is set up.
  - In recordings, the weather changes as new weather comes in. It costs almost nothing more: the video is
    already re-encoded for the date and time.
  - The line isn't wrapped: with many values chosen, put it below or above the date and time.
  - Weather data by Open-Meteo.com (CC BY 4.0; the free service is for non-commercial use). Place search
    based on GeoNames.
- **Text:** your own text on one, two or three lines.
- **Each one has its own settings:**
  - **Position:** any corner, the center of an edge, or the middle.
  - **Fine position:** move it anywhere with the **Left ↔ right** and **Top ↕ bottom** sliders (arrow keys
    move it in small steps), or drag it on the main window's preview. 0 % and 100 % put it right against
    the edge of the picture, outline and background included. **Reset**, or choosing a position again, puts it back on
    the preset spot.
  - **Line alignment:** left, center or right.
  - **Font and size:** any installed font, bold where it has a bold style. Size is in pixels on a 1080p
    picture and scales with the camera's resolution.
  - **Text color.**
  - **Outline:** a line around each letter, with its own color and thickness. Turn off **Outline around the
    date, time and weather** or **Outline around the text** for plain letters.
  - **Background:** a box behind it, so it's easy to read over any picture. Turn on **Background behind the
    date, time and weather** or **Background behind the text**, then choose the color and how solid it is:
    0 % is clear, and at 100 % none of the picture shows through. The box fits itself to the text; **Top and bottom**
    and **Sides** set how far it reaches past the letters, from 0 (right against them) to 100 pixels on a
    1080p picture.
  - If both are in exactly the same spot, the date and time go above the text.
- **Add it to recordings:** FFmpeg draws it into the video. That means re-encoding instead of copying. In
  **Automatic**, the encoder is the graphics card's (NVIDIA NVENC, Intel Quick Sync or AMD AMF) when one
  works, otherwise x264 on the CPU; it's chosen on the **Performance** card. Files come out at
  about the camera's own bitrate.
- **Changes while recording:** the recording that's running changes too, a few seconds after you change
  something here: where it is, its size, colors, outline and background, what it says, and turning the date and
  time or the text on or off. Nothing is missed and no new file is started. Only two changes need a new file,
  which misses a few seconds: a new font, and adding the overlay to a recording that started without it.
  They wait until you've left the settings alone for 10 seconds. (With recordings that aren't split into
  files, those two apply the next time you start recording.) What's already recorded keeps the overlay it was
  recorded with, as it's part of the picture.
- **Show it on the live picture:** the preview and the viewer's live view show it where recordings will
  have it, so you can arrange it before recording. Hover over it on the preview to see the frame you can
  drag.

## Detection (people and vehicles on the timeline)

While recording, Ready RTSP Viewer/Recorder looks for **people and vehicles that move** and marks them on the viewer's
timeline: green for people, blue for vehicles, purple for animals (off by default).

- **What counts:** a person walking, a vehicle driving in, out or parking. Plants and trees blowing in the
  wind, parked cars, and people walking past or getting out of a parked car are not marked. It uses the
  YOLOX-S object detection model, and keeps an eye on each object from frame to frame to tell moving from
  standing still.
- **How long a mark lasts:** a person's mark lasts while they're in view. A vehicle's mark lasts only while
  it's moving: from when it starts driving until it stops, not while it stays parked. A car that drives
  behind the pillar and comes out again is one mark, and so is a person who walks behind something (the
  pillar, a car) and comes back into view within 10 seconds.
- **Partly hidden vehicles:** a car crossing behind the pillar or past parked cars is followed even when only
  part of it shows, so it isn't mistaken for the parked cars it passes.
- **Live:** the recording is checked as it's written, so marks appear a few seconds after someone moves.
- **On the graphics card** (any DirectX 12 card: Intel, NVIDIA or AMD), each picture is looked at in two
  halves, which finds smaller, more distant people. Without one, the CPU looks at whole pictures, fewer per
  second, and may miss distant people. Which one it uses is chosen on the
  **Performance** card.
- **Sensitivity:** *Fewer marks* (only clear sightings), *Normal*, or *More marks* (also unclear, distant
  ones).
- **Look closer at part of the picture:** on the Detection card, **Choose area…** shows a picture from your
  newest recording (or the live preview). Drag a box over the part where people and vehicles look small, such
  as the far side of a parking lot. That part is then also looked at in full detail, so a person crossing the
  back of the lot or a car passing between parked cars is found, not just once they come close. Up to
  640 × 640 pixels is looked at in full detail; a bigger box gets a little less. It adds about half as much
  again to the graphics card's work for detection. It applies from the next recording file and to recordings
  checked from then on; **Remove** goes back to looking at the whole picture the usual way only.
- **Older recordings:** **Check older recordings** goes through every recording in the folder that hasn't been
  checked, newest first, about 8 times faster than real time on a graphics card. To check just one, right-click
  it in the Files tab or the viewer's list and choose **Find people and vehicles**. These checks run at low
  priority, so the PC stays responsive and recording always comes first.
- **Checked by an earlier version:** recordings checked by an earlier version of the detector keep their
  marks. They show "(older check)" in the lists, the viewer offers **Check again**, and **Check older
  recordings** includes them. Checking again uses the current rules: since 1.3.1 vehicles are marked only
  while moving, and since 1.4.2 partly hidden vehicles and people who walk behind something are followed.
- **The lists** show what was found in each recording, e.g. "2 people, 1 vehicle".
- **Where it's kept:** in a `Detections` folder inside the recordings folder, one small file per recording.
  It's deleted along with its recording (including by automatic deletion).
- **Areas to ignore:** **Choose areas…** shows a picture from the camera (or the newest recording). Drag boxes
  over the parts where you don't want marks, such as a busy street or a neighbour's driveway, and click an
  area to remove it. Something counts as in an area when it stands in it (the bottom of it is there). Nothing
  there is marked, alerted about or kept by Keep only activity. It applies straight away, also to the marks
  already on the timeline; they're only hidden, so they come back if you remove the area. **Remove all**
  marks things anywhere again.
- **Privacy:** the video is analysed on this PC; it isn't uploaded anywhere.
- **Cameras that turn:** nothing new is marked while the camera itself turns or zooms (see
  [Moving the camera](#moving-the-camera)). For cameras that can't, this check is off.
- **Limits:** a car hidden for most of the short time it moves (crossing behind the pillar and the parked
  cars in a second or two) can still be missed, and so can very small, distant people: the picture is
  looked at about 0.6 times its full size, so someone at the back of the parking lot is only a few dozen
  pixels tall (unless that part is looked at closer, see above). Overcast or hazy light makes little
  difference; distance does. Animals: the model knows
  cats, dogs and larger animals, not small ones like squirrels or birds.

In the viewer, hover over a mark to see a picture of what was found, what it was and when, and click it to
watch from just before. Its buttons save it as a clip. The
**‹** and **›** buttons by the summary above the timeline (or Ctrl+← / Ctrl+→) jump to the previous or next
one. For a recording that hasn't been checked, the viewer offers **Find people and vehicles**. The viewer's
and the web page's **Activity** lists show a small picture of each find. Both can show only people, vehicles
or animals (see [Viewer](#viewer-ctrlshiftv-or-ctrlshiftf-for-full-screen) and [Web page](#web-page-watch-and-control-from-a-browser)).

### Alerts

Off by default. On the **Alerts** card:

- **Show a Windows notification:** a notification from the tray icon (which then shows even if the app
  doesn't close to the tray). Click it to open the viewer at that moment.
- **Send an alert to my phone:** through [ntfy](https://ntfy.sh), a free notification service with apps
  for Android (Google Play, F-Droid) and iPhone. Install the ntfy app, tap **+** and subscribe to the
  **Topic** shown in the app (a made-up name; **Copy** copies it, **New topic** makes another). Alerts go
  through ntfy.sh unless you type the address of your own ntfy server under **Server** (with an **Access
  token** if it needs one; it's stored encrypted for your Windows account).
- **Include a picture of what was found** (off by default) attaches a picture of the moment.
- **Alert me about** people, vehicles and/or animals, and **at most one alert of each kind every N minutes**
  (5 by default), so someone pottering in the garden doesn't send dozens.
- **Send a test alert** checks it works.

Alerts come while recording, when something new starts moving, not when older recordings are checked.

With either kind of alert on, you're also told:

- **when nothing has been recorded for a minute** though it should be, whatever the reason: the camera is
  gone or never answered, its picture froze, the drive is full. The alert says since when and, if the app
  knows, why. If the phone alert can't be sent (the network is often what took the camera away), it's tried
  again until it gets through or recording is back. A camera that comes and goes is told about at most every
  half hour;
- **when it's recording again**, with the time that's missing;
- **when the drive is almost full.**

**Privacy:** phone alerts leave your home network: they go through the ntfy server to your phone, with the
time, the camera's file name prefix and, if you chose it, the picture. On ntfy.sh, anyone who knows a topic's
name can read it, so keep the made-up name to yourself, or use your own ntfy server with an access token.
ntfy.sh keeps pictures for a few hours. Windows notifications stay on the PC.

## Other settings

The cards not described above.

**General**

- **Keep running in the system tray when I close the window:** the close button hides the app to the
  notification area instead of exiting, and recording carries on. The tray icon's lens turns red while
  recording. Click the tray icon to bring the window back. Right-click it to open the viewer, start or stop recording, or **Exit**. Starting the app again
  also brings the hidden window back, since only one copy runs per settings folder. Windows 11 first puts
  new tray icons under the **^** (hidden icons) arrow; drag it onto the taskbar to keep it visible.
- **Settings and logs:** the folders the app keeps them in (see [How it behaves](#how-it-behaves)).

**Viewer**

- **Viewer shortcut:** click the box and press a new combination (Ctrl, Alt or the Windows key plus a key).
  Backspace removes it, and **Default** goes back to Ctrl+Shift+V. The shortcut works system-wide, even while
  the app is minimized or in the tray. While the app is running, other programs don't receive that
  combination. Many programs use Ctrl+Shift+V to paste as plain text, so pick something else if you
  rely on that. If another program already owns the combination, the box says so, and the shortcut then
  works only while Ready RTSP Viewer/Recorder is the active window.
- **Full-screen viewer shortcut:** opens the viewer straight into full screen, and pressing it again closes
  the viewer. If the viewer is already open in a window, it goes full screen. It's set the same way as the
  viewer shortcut, and **Default** goes back to Ctrl+Shift+F. Some programs use Ctrl+Shift+F to search
  (for example Find in Files), so pick something else if you rely on that.
- **Click the picture to pause and play** (on by default): a click on the viewer's picture pauses or plays.
  Turn it off if you'd rather a click did nothing. Double-clicking still switches full screen either way.

**Web access:** see [Web page](#web-page-watch-and-control-from-a-browser).

**Recording** (the rest of it is under [Using it](#using-it))

- **FFmpeg (does the recording):** leave the box empty and the app finds `ffmpeg.exe` by itself (the line
  under it says which one it uses), or click **Browse…** to pick one.

**Performance:** the settings that change how hard the PC works, in one place. Recording on its own copies
the camera's video and uses very little CPU; the heavy work is finding people and vehicles, and adding the
date/time or text to recordings.

- **Finding people and vehicles runs on:** *Graphics card if possible* (recommended; it looks closer and
  finds more distant people) or *CPU only*. See [Detection](#detection-people-and-vehicles-on-the-timeline).
- **Encoder for recordings with the date/time or text:** *Automatic* (the graphics card's video encoder
  when it works, otherwise the CPU) or *Software* (x264 on the CPU). Used only when the overlay is added to
  recordings, from the next recording.
- **Preview buffer:** how many milliseconds of video the preview and the viewer's live picture keep in
  hand. Lower means less delay, higher is smoother over a weak network. Recordings aren't affected.

**Updates:** the version, checking for updates, what's new in a new version, and links to the source code,
the releases and the issues page. See [Updates](#updates).

## Web page (watch and control from a browser)

Watch and control the app from a phone, tablet or another computer's web browser on your home network. It's
off until you turn it on.

1. In **Settings**, on the **Web access** card, type a password (at least 8 characters) and click
   **Set password**.
2. Tick **Watch and control the app from a web browser**. The first time, Windows may ask whether to allow
   the app on networks: allow it on **private networks**. The port is 8080 unless you change it.
3. On the phone or computer, open the address shown there (for example `http://192.168.1.50:8080`) and sign
   in. **Copy address** copies it, and **Open in my browser** opens the page on this PC.

The page works like the viewer:

- **Live picture**, sent as the camera sends it (not re-encoded, so it costs the PC very little). A browser
  that can't play the camera's video format (for example H.265 in Firefox) gets a lighter picture made of
  JPEGs instead. The live picture is only fetched from the camera while someone is watching.
- **Timeline** for the chosen period (this recording, the last 15 minutes to 4 days, a day, or from–to), with
  the recordings and the colored marks. Click or drag on it to jump there. Under it: previous and next
  activity, back and forward, one picture back and forward, play and pause, **LIVE**, speed (¼× to 16×),
  sound, **save a clip** (press it where the clip should start and again where it should end; it's made on
  the PC and downloaded, up to 60 minutes), **save a picture** and full screen. Times are the PC's clock time, even on a phone set to another
  time zone. Playing on past the end of a recording carries on with the next one, and catching up with the
  recording being made switches to live.
- **Keys** (on a computer): the same as the viewer's. Space plays or pauses, Left/Right go back and forward
  (Shift for a minute), Ctrl+Left/Right jump between activity, comma and period step one picture, L or End
  go live, Home goes to the first recording shown, S saves a picture, C marks a clip's start and end (Esc
  cancels it), M switches the sound, Up/Down change the volume and F switches full screen.
- **Move the camera** (only for cameras that can): the button with four arrows shows the pad. See
  [Moving the camera](#moving-the-camera).
- **Activity:** what was found, newest first, with a picture of each. Tap one to watch it; the scissors next
  to it download it as a clip, with 5 seconds before and after. The **People**, **Vehicles** and **Animals**
  buttons above the list hide or show each kind, on the timeline and in the list (kept on that device).
- **Recordings:** play, download, or check for people and vehicles (one, or all those shown that haven't been
  checked).
- **Status:** recording state, current file, time to the next file, bitrate, free space, detection, the
  version and updates, and a link to the GitHub page.
- **Settings:** the recording settings (while not recording) and the detection settings.
- **Record / Stop** at the top starts and stops recording. Stopping asks first.

The camera's address and password, deleting recordings (by age, for space, or keeping only activity), areas to
ignore, alerts and the web access settings can only be changed on the PC.

Keeping it safe:

- The password is stored as a salted hash, never in plain text. **Keep me signed in on this device** keeps a
  browser signed in for 30 days, otherwise for 12 hours. Changing the password signs every browser out.
- After 5 wrong passwords from one address, it waits 30 seconds before trying again, then longer for each
  further wrong password (up to 15 minutes).
- Only addresses on the home network can open the page (including Tailscale's 100.x addresses), unless
  **Also allow connections from outside the home network** is ticked.
- The page isn't encrypted (plain http), like most home cameras' own pages. To watch away from home, use a
  VPN such as [Tailscale](https://tailscale.com) or your router's VPN rather than forwarding a port to the
  internet.
- Sign-ins, wrong passwords, downloads, moving the camera, and recording or settings changes made from the
  page are written to the **Log** tab with the address they came from.

## Ready RTSP Viewer (viewer only, on another PC)

The "Viewer only" installation is the app's viewer on its own, for another PC in the house: it shows the
live picture and the recordings of the PC that records, through that PC's
[web page](#web-page-watch-and-control-from-a-browser). Nothing is recorded or stored on the viewer's PC.

1. On the PC that records, turn the web page on (**Settings**, **Web access**: a password, then tick
   **Watch and control the app from a web browser**).
2. On the other PC, run Setup and choose **Viewer only (Ready RTSP Viewer)**.
3. The first time it starts, the **Connection** window asks for the recording PC's address (as shown under
   **Web access** on that PC, for example `192.168.1.50:8080`) and the web page's password. **Find** looks for
   it on the home network. **Remember the password** keeps it encrypted for your Windows account, so the
   viewer connects by itself next time.

It's the same viewer as on the recording PC (see [Viewer](#viewer-ctrlshiftv-or-ctrlshiftf-for-full-screen)):
live picture in its original quality (H.265 included), the timeline and activity bar with the people and
vehicle marks, the recordings list, playing any recording, jumping, frame by frame, full screen, sound,
**Record** and **Stop**, [moving the camera](#moving-the-camera), and checking recordings for people and
vehicles. The differences:

- **Connection** (bottom left) changes the recording PC or its password, and has the Updates card (the
  version, updates and links) and **Save logs…** and **Report a problem…** (see
  [Problems and logs](#problems-and-logs)). Closing the viewer closes the app.
- The recordings stay on the recording PC: there's no folder to open, and **Open in the default player** and
  **Show in folder** aren't there. Snapshots are saved in `Pictures\Ready RTSP Viewer` and clips in
  `Videos\Ready RTSP Viewer` on the viewer's PC (the recording PC makes the clip and sends it).
- Stepping back one picture at a time needs FFmpeg on the viewer's PC too (`winget install Gyan.FFmpeg`);
  everything else works without it.
- The settings (camera, recording, detection, overlay) are changed on the recording PC.
- If the recording PC is off or out of reach, the viewer says so and reconnects by itself when it's back. If
  its password was changed, click **Connection** and type the new one.
- On the recording PC, the viewer counts as someone watching (that PC waits with installing updates), and its
  **Log** tab names it "the viewer app".

Away from home, use a VPN such as [Tailscale](https://tailscale.com) on both PCs and type the recording PC's
Tailscale address in the Connection window.

## Viewer (Ctrl+Shift+V, or Ctrl+Shift+F for full screen)

Press **Ctrl+Shift+V** from anywhere, even with the app minimized or in the tray, or click **Viewer** under the
preview, to open a large viewer window. **Ctrl+Shift+F** opens it in full screen. It shows the live stream
and works like a DVR for the current recording:

- **Click to pause:** click the picture to pause, and click again to play. A double-click switches full
  screen and leaves playing or paused as it was. It can be turned off in Settings, on the **Viewer** card.
- **Full screen:** double-click the picture to go full screen, and double-click again to leave. In full
  screen the controls float over the bottom of the picture and disappear after 2 seconds without mouse
  movement. Move the mouse to bring them back. They stay up while the mouse is over them.
- **Closing:** the **✕** button at the right end of the controls closes the viewer, including in full
  screen, where there's no title bar.
- **Buttons:** the viewer's buttons are flat. One is shaded only while the mouse is on it, while its menu is
  open, or while it's on (**Files** with the list open, or mute).
- **Settings:** the gear button just left of **✕** opens the Settings page in a window of its own, in front
  (or brings that window forward if it's open already), so you can change a setting without leaving the
  viewer. Closing that window puts the page back in the main window. Ready RTSP Viewer (the viewer-only app)
  has no gear: its settings are the Connection window, which **Connect** opens.
- **Timeline:** covers the current recording, from when you pressed Record until now (or a longer period;
  see **Activity period** below). Drag or click it to
  replay any moment. Replay plays smoothly across the split files, and the badge switches between
  **LIVE** and **REPLAY**, showing how far behind live you are.
- **Activity period:** the button to the right of the time (**This recording** at first) sets how much the
  timeline and its activity bar cover. Choose **15 minutes**, **30**, **60** or **120 minutes**, **6**, **12**,
  **24**, **36**, **48**, **72** or **96 hours**, or **Custom time…** (1 minute to 31 days). The timeline then
  runs from that long ago until now, across all the recordings in the folder, with the people and vehicles
  found in them. Click a mark, or anywhere on the timeline, to play that moment. A stretch with nothing
  recorded skips ahead to the next recording. The summary counts what was found in the period. If some
  recordings in it haven't been checked yet, **Check N recordings** checks them, newest first. The choice
  stays until you change it or restart the app; **This recording** goes back to the current recording.
  A file played from the list that's older than the period shows on its own timeline.
- **Marks:** each find is a bar as long as it lasted. On a long period, finds too close together to tell
  apart are drawn as one pill with their number, in their colours in proportion. The mouse needn't be right on
  a mark: the nearest one within about 12 pixels is picked. Hover over a mark for a card with a picture of
  what was found, what it was and when. The mark under the mouse grows, so it's easy to pick out among its
  neighbours, and the card follows as you move along the timeline. Where there are several (a pill, or marks
  on top of each other), the card says which one it shows (`2 of 5 here`), and ‹ › or the mouse wheel step
  through them; a click on the mark watches the one the card shows, and a shorter period spreads them out.
  The card stays open while the mouse moves up onto it. The icons under its text (hover over one
  for what it does): **Quick save** and **Adjust clip length** work as they do in the **Activity** list
  (below), then **Auto play newest to oldest** (◀) and **Auto play oldest to newest** (▶) start auto play
  from that find (below). On a pill (or marks on top of each other), newest to oldest starts from the newest
  of them, unless you stepped to another one with ‹ › or the wheel: then it starts from that one.
  A click on the picture watches the find (a find you've watched says so). The card stays open while the mouse is on the mark or on the card,
  also while recording moves the timeline along and in full screen (the controls stay up meanwhile), and
  closes a moment after the mouse leaves. The picture can be turned off: untick **Show a picture
  when hovering over a mark** at the bottom of the activity period menu, or in a mark's right-click menu.
- **Timeline views:** the button at the right end of the activity bar (it shows the view in use) opens a menu
  of four ways to draw the finds; the choice is kept:
  - **Grouped**: the bars described above, with finds close together sharing a numbered pill;
  - **Ungrouped**: a bar for every find, even where they crowd each other;
  - **Lines**: a thin line where each find starts, in its colour. The line under the mouse turns red;
  - **Lines paged**: the lines, 40 finds at a time, newest first. With more than 40, page numbers under the
    timeline (`‹ 1 2 3 ›`) go back through the older ones (› is older, ‹ newer), and the timeline shows a page's
    part of it at a time, so its finds spread out: page 1 has the newest 40, from now back; page 2 the 40 before
    them, carrying on back from where page 1 starts; and so on, the last page back to the start of the period.
    Two pages meet midway between the older page's newest find and the newer page's oldest. The timeline's ends
    show where the page starts and ends, and dragging or clicking it moves
    within that part; while playing outside it (say, live), its handle waits at the end. Hover over a page
    number for the finds and times on that page. Auto play, and a find picked in the Activity list, turn to the
    page their find is on, and **Live** turns to page 1. The other views show the whole period again.
- **Auto play:** right-click a mark and choose **Auto play forward** or **Auto play reverse**, or use the ◀ (newest
  to oldest) and ▶ (oldest to newest) icons on its hover card; or **Auto play from the first not watched** (below), or **Resume auto play** (in the
  same menus: where auto play was the last time, the same way, also after closing the app). The finds play one
  after another, each from just before it starts to just after it ends: from that one on through the later
  ones (forward) or back through the earlier ones (reverse). Finds that overlap play straight on. The stretch
  playing lights up on the timeline. A bar, centered, shows a countdown of the time left in the find,
  which one is playing of how many and which way (`Currently playing 4/34 · Reverse`), the day and time it was
  recorded, what was found, and buttons:
  - at its left edge, **Move** puts the bar at the top of the picture, or back at the bottom; the place is kept
    until you move it again;
  - left of the countdown: the left button goes to the older find and the right one to the newer, so going
    forward they are **Back in queue** and **Next in queue**, and in reverse **Next in queue** and **Back in
    queue** (hover over one for which it is); between them **pause / play**; then **Replay currently playing
    clip** (from just before the find starts), and **Resume**, which goes back to where auto play was before this one (say, after closing it by mistake, or
    where you left off last time), the same way, and on from there. If the timeline doesn't reach back that
    far, it first shows a longer period;
  - **Quick save** (saves the find while it plays on) and **Adjust clip length** (opens the **Save a clip**
    window; auto play waits, paused, meanwhile);
  - **Auto play controls only** hides the timeline and the other controls while auto play plays, leaving only
    this bar at the bottom (in full screen too, also while the mouse is still). It stays that way, also for the
    next auto play, until you click it again; when auto play ends, the timeline and the controls come back.
    Meanwhile, double-click the picture to switch full screen;
  - **Close** (×) ends auto play (so does **Live**, below);
  - **Hide** (full screen only) takes the bar off the picture for now: it shows again with the controls when you
    move the mouse, and only with them until you click the button again or the next auto play.

  At the bottom, the bar sits at the top of the controls, which extends their dark background up in full screen.
  In full screen, when the mouse is still and the controls hide, only what's playing stays across the bottom of
  the picture: the countdown, which one it is, when it was recorded and what was found. The controls and the
  whole bar come back when you move the mouse. At the top, it's a dark bar across the top of the picture.

  Auto play is a mode of its own, which only **Close** or **Live** (its button, L or End: the live picture)
  ends. Meanwhile the playback buttons under the timeline (back and forward, frame by frame, pause / play) are
  greyed out and do nothing (hover over one and it says so, in bold), and so do their keys; Space pauses and
  plays auto play, and Esc leaves full screen. A find you click on the timeline or in the Activity
  list (or Ctrl+← / →) is where auto play goes on from. After the last find on the timeline (or if the live
  picture takes over), it pauses there and the bar says **Done**; **Back in queue** or **Replay currently
  playing clip** carries on.
- **Watched finds:** a find counts as watched once it has played on to its end (by auto play or not; jumping
  past it doesn't count). Watched finds are dimmed on the timeline and ticked **Watched** in the Activity list,
  and the hover card says so. Right-click a mark (or a find in the Activity list) for **Mark as watched** or
  **Mark as not watched**, and **All the finds on the timeline** to mark them all one way.
  **Auto play from the first not watched** (in the same menus) plays forward from the oldest find on the
  timeline you haven't watched. The app keeps which finds were watched (for a year) in `watched-finds.txt` in
  its settings folder.
- **People, Vehicles, Animals:** at the right of the bar above the timeline (left of the next-file countdown),
  each in its colour. Click one to hide that kind from the timeline, the Activity list and ‹ / › (its dot
  becomes a ring and its name is dimmed), and again to show it. The summary says how many are hidden.
  A kind detection isn't set to look for is greyed out. The choice is kept.
- **Which recording:** while a find (or a recording from the list) plays, the recording's file name shows
  under the date and time, at the left of the bar above the timeline.
- **Pause** freezes the live picture. **Play** then carries on from that moment out of the recording, so
  nothing is missed.
- **Live / Replay:** the switch in the middle of the buttons shows which one is on the screen: **Live** has a red
  dot while the live picture plays, and **Replay** is lit blue while a recording does (neither while live is
  paused). Clicking one shows a note over the picture that fades away after a couple of seconds:
  - **Live** goes back to the live picture (**LIVE VIEW ACTIVE**), or says it's **already active**;
  - **Replay**, while you're watching live, says **Click timeline for replay**: that's where a replay starts.
- **Back and forward buttons:** each jumps 10 seconds by default. Right-click either one to choose another
  length (1 second to 10 minutes), or **Custom…** for any length up to 24 hours, optionally for both
  directions. The buttons show the current length, and ← / → use the same lengths. At the live picture there's
  nothing ahead to jump to, and clicking forward says so.
- **Speed:** the button left of **Live** (it shows the speed, 1× at first) plays recordings at ¼×, ½×, 1×,
  1.5×, 2×, 4×, 8× or 16×; `[` and `]` go one slower or faster, and `=` back to 1×. The speed is kept, and
  it holds as you jump around, pick a find or move on to the next recording. Auto play plays its finds at
  it too, its countdown running that much faster or slower. The live picture always plays at 1×. You can
  still choose a speed while watching live: it's used for the next recording you play.
- **Frame by frame:** the |◁ and ▷| buttons (or `,` and `.`) step one frame back or forward and pause. Going
  forward uses the player itself. Going back shows the exact earlier frame, decoded by FFmpeg, so it works
  on any recording. The time then shows hundredths of a second, and **Snapshot** saves that exact frame.
  **Play** carries on from the frame on screen.
- **Activity:** the first tab of the Files list (it opens on it) shows everything found on the timeline,
  newest first, with a small picture of each (made the first time it's shown, then kept with the detection
  results). Click one to watch it from just before. Hover over one (or choose it) and two buttons show by its
  text: **Quick save** saves its clip straight away, and **Adjust clip length** opens the **Save a clip**
  window to add time before and after it first. Quick save saves the find with the extra time the window would
  start with (5 seconds before and after, or the extra time you chose to keep), and its tooltip shows the exact
  times. While it saves, the button turns; then a green tick stays by the find (click it to show the clip in
  its folder) and the status line names the clip. A find that has only just happened is saved once its last
  seconds are recorded. Right-click a find for the same two choices, and for auto play from the first not
  watched and marking it watched or not (see **Watched finds** above).
  Show a longer
  [activity period](#viewer-ctrlshiftv-or-ctrlshiftf-for-full-screen) to see more.
- **Clip:** saves part of the recordings as an MP4 of its own. Use the buttons on a find in the Activity
  list, or right-click a mark on the timeline (or a find) and choose **Quick save** or **Adjust clip
  length…**; or press the **Clip** button (its scissors icon, or C) where it should start (it becomes a big
  red **End clip**, the round handle on the timeline turns red and glows until you grab it, and the stretch
  shows on the timeline),
  move to where it should end (drag the round handle, play or jump) and press it again. A note above the
  timeline says so while you mark one: **Got it** closes it, **Don't show this again** turns it off. Esc
  cancels a clip being marked. Adjust clip length and C open the **Save a clip** window; Quick save saves
  without it.
- **Save a clip window:** shows the recording from 3 minutes before the clip to 3 minutes after, with a player
  of its own, and plays the clip once. Under the picture, a strip of pictures covers those minutes, with the
  clip between two yellow ends and what was found marked in color (striped parts had nothing recorded). Drag
  an end to add time to the clip or take it away; when you let go, the first or last few seconds of the clip
  play, then pause. ← / → move the chosen end by a second (Shift: 10 seconds); click an end to choose it. You
  can also type the times (further out than 3 minutes, the strip shows more). Click the strip, or drag the
  slider under it, to watch any moment; |◁ and ▷| (Home and End) watch the start and the end of the clip, and
  **Play clip** (or P) plays all of it. Space plays and pauses, M mutes; the viewer itself is silent while the
  window is open. A find's clip starts with 5 seconds before and after. **Reset to activity only** (or R)
  moves the yellow ends back to just what was found and plays it (for a clip marked with C, **Reset to what
  you marked**). Tick **Start the next clips with this extra time** to keep the extra time of the clip you
  save (say 20 s before and 15 s after) for the next clips, from a find or marked with C, and for **Quick
  save**. **Save clip** (or Enter) saves it in a `Clips` folder inside the recordings folder (never deleted by
  the app); **Show in folder** then finds it, and you can change the ends
  and save again. **Cancel** or Esc closes the window. A clip can be up to 60 minutes, across several
  recording files, and is a copy of the recorded video (no re-encoding), so it starts at the keyframe just
  before.
- **Files:** opens the list on its **Activity** tab (above). The **Recordings** tab lists the recordings in
  the recordings folder, newest first. Double-click one (or right-click, **Play here**) to play it in the
  viewer. A file from the current recording plays on the recording's timeline. An older file plays on its
  own (badge **PLAYBACK**) with its own timeline, then carries on with the next recording in the folder.
  Right-click also offers **Open in the default player** and **Show in folder**. In full screen the list
  floats over the right side of the picture.
- **Next file in:** while recording, a badge counts down to the next new file. It turns yellow at 80 % of
  the file length and red at 90 %.
- **Record / Stop recording** and **Connect / Disconnect** control the same recording and connection as
  the main window. You can still replay the recording while disconnected.
- **Snapshot** (the camera icon, or S) saves the picture on screen to the recordings folder. The file is
  named after the moment it shows, which is useful when replaying. Clip and Snapshot show only their icons;
  hover over one for what it does.
- **Move the camera** (the four arrows, or P; only for cameras that can): shows the buttons to turn and zoom it
  over the live picture. See [Moving the camera](#moving-the-camera).
- **Volume** goes up to 125 % like VLC's; above 100 % boosts quiet audio, and the percentage turns amber.
  Volume and mute are the viewer's own settings. The small preview in the main window is silenced while
  the viewer is open, so you don't hear the sound twice.
- **Rewinding needs a recording.** It covers the current recording, or the last one after you stop (with an
  activity period, the recordings in the folder from that period, even when you're not recording). Live
  is always about 4 seconds ahead of the furthest point you can replay, because the newest seconds
  aren't written to disk yet.

| Key | Action |
| --- | --- |
| Space | Pause / play (during auto play, auto play's) |
| ← / → | Back / forward 10 seconds or your chosen length (hold Shift for 1 minute) |
| , / . | Previous / next frame |
| L or End | Go to live (during auto play, this closes it) |
| Home | Start of the recording |
| Ctrl+← / Ctrl+→ | Previous / next person or vehicle |
| Ctrl+R | Start / stop recording |
| S | Snapshot |
| C | Start / end a clip (then the Save a clip window opens) |
| M | Mute |
| P | Show / hide the buttons to move the camera |
| Alt+arrows, Alt and + / − | Turn / zoom the camera while they're held |
| ↑ / ↓ | Volume |
| [ / ] | Play recordings slower / faster (¼× to 16×) |
| = | Normal speed (1×) |
| F11 or F (or double-click) | Full screen |
| Esc | Cancel a clip being marked, leave full screen, or close the viewer (not during auto play: its × ends it) |
| Ctrl+Shift+V (or your shortcut) | Close the viewer, or bring it to the front if it's behind |
| Ctrl+Shift+F (or your shortcut) | Full screen; in full screen, close the viewer |

## How it behaves

- **No re-encoding.** Video is copied exactly as the camera sends it, so CPU use is very low. The exception
  is when the date/time or text overlay is added to recordings (see [Overlay](#overlay-date-time-weather-and-text-on-the-video)).
- **Keeps the PC awake.** While recording, Windows doesn't put the PC to sleep by itself; the screen still
  turns off as you've set it. Choosing Sleep, closing the lid or a nearly empty battery still put it to sleep,
  and some laptops sleep anyway while on battery. Nothing is recorded then, and the log says how long it was.
- **No gaps between files.** A new file starts on the next keyframe after the interval, so each file can be
  a second or two longer than the length you set.
- **Recording is independent of the preview.** It uses its own connection to the camera and keeps running if
  you disconnect the preview. Some cameras limit how many connections they accept, so if one fails, check the
  camera's limit.
- **Rests when nobody's looking.** While the window is in the tray, or once it has been minimized for
  10 seconds, the preview disconnects from the camera, and it reconnects when you open the window again. If
  the preview's sound is on, a minimized window keeps playing so you can still listen. Recording, detection
  and the web page aren't affected.
- **Auto-reconnect.** If the camera drops off, both the preview and the recording retry, waiting 2 s, then
  4 s, and so on up to 30 s between attempts. Recording continues in a new file.
- **When the clocks go back,** one hour happens twice, and a recording could get the name of one made an hour
  earlier and overwrite it. So files made the second time round get `_repeat` in their names, such as
  `camera_repeat_2026-11-01_01-15-00.mp4`. Recording misses a few seconds when that hour starts and when it
  ends. (One continuous file isn't split.)
- **Readable errors.** When the camera can't be reached, the panel says why, for example a wrong password
  (401), a wrong stream path (404), a camera that doesn't respond, or a server that doesn't accept TCP (461).
  The full FFmpeg output is on the **Log** tab.
- **Clean shutdown.** Stopping, exiting the app (it asks first while recording) and Windows shutdown all
  finish the current file properly. If the app crashes, FFmpeg is killed with it, and the MP4 written so far stays playable.
- **Files tab.** Lists the recordings in the output folder. Double-click a file to play it, or right-click
  it for **Show in folder**.
- **Snapshot.** Saves a PNG of the preview to the output folder.

Settings are saved in `%AppData%\RtspRecorder\settings.json`. To keep separate settings, for example one
copy per camera, set the `RTSPRECORDER_SETTINGS_DIR` environment variable to another folder before
starting the app. The URL and password are encrypted for your
Windows account.

A copy is kept beside it, `settings.backup.json`. If the settings file is ever damaged, for example by a
power cut, the app uses the copy, repairs the file and notes it in the log. (To start over with new settings,
close the app and delete or rename `settings.json`.)

### Problems and logs

The app keeps a daily log in `%AppData%\RtspRecorder\logs` (`RtspRecorder_<date>.log`), beside the logs of
updates; those older than 30 days are deleted by themselves. Each line is marked `[Info]`, `[Warning]`
(something didn't work, such as a camera that can't be reached or a weather update that failed) or `[Error]`
(an error inside the app, with its details). Crashes are written there too, and the first line each time names
the app's version and Windows.

- **Save logs…** (on the **Log** tab and on the **Problems and logs** card in Settings) puts what a report
  needs into one text file, saved where you choose (the desktop the first time, then the folder you used
  last): the version, the Windows version, how the app is set up (recording, overlay, encoder, weather,
  detection, alerts, web access, updates; nothing personal), the last 7 days of the log and the logs of the
  last updates. Under the button it then says where it went, with a **Show in folder** link.
- **Report a problem…** saves the logs the same way and opens a new issue on GitHub with the version and
  Windows filled in; drag the saved file into it.
- **Nothing personal is kept:** your user name and this PC's name, the home folder in paths
  (`C:\Users\<name>` becomes `%USERPROFILE%`), email addresses, IP addresses (IPv4 and IPv6, such as the
  address of a browser that signed in to the web page), the camera's address and any
  login in it, the address of an MQTT broker and the user name for it, the place chosen for the weather and
  its coordinates are masked as each line is written, and
  again when the file is saved. The names of cameras and of the positions saved in them aren't logged.

## Building from source

```powershell
cd RtspRecorder
dotnet publish -c Release -o ..\publish
```

This needs the .NET 10 SDK. The project uses WPF with the Fluent theme, LibVLCSharp for the preview, and
FFmpeg's segment muxer for recording. The recording logic is in `Services\FfmpegRecorder.cs`.

There are tests (xUnit) for the log's masking of personal details (what must be masked and what must stay),
the date and time's format, its outline and background, changing it while recording, noticing that nothing is being recorded, the names used when the clocks go back,
the settings file's copy, the updates' logs, finding and moving cameras (against a pretend camera on this PC),
the temperature and humidity from your own sensors (reading their messages, and the connection, against a practice MQTT broker on this PC),
and telling a camera that turns from things that move in front of it:

```powershell
dotnet test RtspRecorder.Tests
```

To build the installer (needs Inno Setup 6, `winget install JRSoftware.InnoSetup`):

```powershell
.\installer\build.ps1
```

This publishes a self-contained build into `installer\stage` and compiles `installer\RtspRecorder.iss` into
`installer\Output\ReadyRTSPViewerRecorder-<version>-Setup.exe`. The version comes from `<Version>` in
`RtspRecorder\RtspRecorder.csproj`. Keep `AppId` in the script unchanged so new versions upgrade the
existing install. `installer\ThirdPartyNotices.txt` lists the bundled open-source components (LibVLC and
LibVLCSharp are LGPL-2.1-or-later) and is installed next to the app.
