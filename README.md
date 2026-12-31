# Phone Corner

Your Android phone's screen in the bottom-right corner of your Windows laptop: a borderless window with
rounded corners that sits above the taskbar. Touch it on the laptop's touchscreen and the phone reacts.

Two ways to connect:

| Mode | Needs on the phone | Video | Touch | Delay |
|---|---|---|---|---|
| **ADB** (default) | Developer options → USB debugging (once) | [scrcpy](https://github.com/Genymobile/scrcpy), H.264, up to 60 fps | Real multi-touch | Lowest (~35–70 ms) |
| **KVM** | Nothing (no developer mode) | ESPKVM / PiKVM HDMI capture, MJPEG | USB mouse (the phone sees a mouse, not a finger) | Higher; see the stats overlay |

## Download

The [Releases page](https://github.com/arduino12/phone-corner/releases) has:

- `PhoneCorner-<version>.zip`: the app. Unzip it anywhere and run `PhoneCorner.exe`; keep the DLLs
  next to it (they are Microsoft's WebView2 parts, used by PicoKVM mode). It needs .NET Framework 4.8,
  which ships with Windows 10 and 11.
- In release v1.0.0: the patched ESPKVM firmware for KVM mode (real touchscreen, USB headset), for the
  Waveshare ESP32-P4-ETH. See [KVM mode](#kvm-mode-no-developer-mode).

## Run

1. Install scrcpy once: `winget install --exact Genymobile.scrcpy`
2. Download `PhoneCorner.exe` from the Releases page, or build it:
   `powershell -ExecutionPolicy Bypass -File build.ps1` (uses the C# compiler that ships with
   Windows; no SDK needed). Output: `bin\PhoneCorner.exe`.
3. Plug the phone in by USB with USB debugging on, then start `PhoneCorner.exe`.

While connected over USB, the app switches the phone's adb to Wi-Fi as well (port 5555), so you
can unplug the cable afterwards. If the phone reboots you need the cable once more, or pair it under
Developer options → **Wireless debugging** (the app finds paired phones over mDNS).

## Using it

- **Toolbar** (the pill above the phone):
  - **⠿ drag:** move the phone anywhere. It snaps to the nearest corner of the screen you drop it
    on, and this works across monitors.
  - **— minimize:** hides the phone and leaves the pill in the corner. Tap it again to bring the
    phone back.
  - **✕ close:** asks before quitting.
- **Hotkey** `Ctrl+Alt+P` or a left-click on the tray icon shows or hides the phone.
- **Tray menu** (right-click the tray icon):
  - Mode
  - Size (40–90 % of the screen height)
  - Resolution
  - Corner and corner style
  - Monitor
  - ADB options: USB/Wi-Fi, phone screen off while mirroring, phone audio on the laptop
  - KVM options
  - Start with Windows

### Resolution (ADB mode)

| Setting | What it does |
|---|---|
| **Match window** (default) | The phone encodes video at exactly the window's size, so the PC doesn't shrink anything. Sharp, lowest delay, hardware decoding. |
| 1280 / 1600 / 1920 px | Fixed long side. Uses the OpenGL renderer, which smooths properly when shrinking. |
| **Original** | The phone's native 1080×2340, shrunk smoothly by OpenGL. Decoded in software (more CPU). |

The Direct3D renderer that scrcpy uses by default shrinks the picture without smoothing, which makes
text look rough. That's why every option except "Match window" switches to OpenGL.

### Size → Pixel-perfect 1:1

One phone pixel is one screen pixel.

- **ADB mode:** a 1080×2340 phone doesn't fit on a 1080-pixel-tall screen, so the phone itself
  renders at the window's size for as long as it is mirrored.
  - It uses `wm size` and a proportional `wm density`. On a 1080p laptop that's 432×960 at 192 dpi
    instead of 1080×2340 at 480, with the same layout. Sides are multiples of 16 because phone
    encoders pad any other width.
  - Your previous values are restored when mirroring stops.
  - A small watcher process on the phone also restores them if the cable is pulled or the app is
    killed (tested: back to normal within about 4 s of a hard kill).
  - Catch: apps that don't redraw after a live density change can look oversized until you reopen
    them. YouTube does this.
- **KVM mode:** the window is exactly the size of the phone inside the capture (354×768 from a
  1024×768 EDID), with no scaling.

### Hebrew and other languages (ADB mode)

**ADB options → Keyboard: physical** (the default) makes scrcpy show up on the phone as a real USB
keyboard (UHID). The phone's own keyboard languages then apply.

- Switch language on the phone side with Shift+Space or Ctrl+Space. Windows' own Alt+Shift
  doesn't change the phone's language.
- The older "injected" mode can only type characters on an English key map. Hebrew comes out as
  English letters, and the log shows "Could not inject char u+05d7".
- If the phone's on-screen keyboard stops appearing while you mirror, turn on Settings → General
  management → Physical keyboard → Show on-screen keyboard.

## KVM mode (no developer mode)

Wiring:

```
S24 USB-C ──► dock ──HDMI──► ESPKVM / PiKVM (HDMI in)
                └──USB◄───── KVM's USB HID port (keyboard + mouse to the phone)
```

1. On the phone, choose **screen mirroring** for the HDMI output, not Samsung DeX.
2. On ESPKVM, set the video codec to **MJPEG**. The app doesn't decode H.264.
3. Change ESPKVM's default password first. The device refuses everything else until you do.
4. Tray → **Edit settings…** and set:
   - `"KvmType": "espkvm"` or `"pikvm"`
   - `"KvmUrl": "https://192.168.x.x"`
   - `"KvmUser"`
   - `"KvmPassword"`

   Then **Reload settings**. The password is encrypted with Windows DPAPI as soon as the app reads
   it. The KVM's self-signed certificate is pinned on the first connection (`KvmCertThumbprint`).

How it works:

- The app finds the phone inside the HDMI picture (black bars left and right in portrait, top and
  bottom in landscape) and crops to it. Set `KvmPhoneAspect` (short side / long side) for phones
  other than the S24.
- The ESP32-P4's camera interface limits ESPKVM to small HDMI modes, so give it a 1024×768 EDID.

**Touch with the patched ESPKVM firmware (recommended):**

The patched firmware on the [Releases page](https://github.com/arduino12/phone-corner/releases)
(source: branch [`phone-touch-mic`](https://github.com/arduino12/espkvm/tree/phone-touch-mic) of
[arduino12/espkvm](https://github.com/arduino12/espkvm), a fork of
[espkvm/espkvm](https://github.com/espkvm/espkvm) v.0.76.0)
adds a real 5-finger HID touchscreen to the KVM's USB port: Digitizer / Touch Screen, bound by Linux
hid-multitouch, with `INPUT_PROP_DIRECT`.

- **Pointer: real touchscreen** sends every finger as a full frame on `/ws` opcode `0x0A`:
  `n`, then `n` × {id, flags (bit0 = touching), x u16, y u16} in 0..32767.
- The phone gets real taps, drags and pinch, with no cursor.
- Verified on the S24: a tap at (0.50, 0.26) of the window arrived as
  `ABS_MT_POSITION` (0x402E, 0x2160) = (0.501, 0.261).
- How it was flashed: an OTA trial (`POST /api/v1/system/update?trial=600`), which rolls back
  unless confirmed with `/update/keep`.

**Keyboard in KVM mode:**

- Touching or clicking the phone window gives it keyboard focus. A blue frame shows that typing
  goes to the phone.
- Keys go out as physical keys over the KVM's USB keyboard: ESPKVM uses a boot report on opcode
  0x03; PiKVM gets per-key `KeyboardEvent.code`.
- The phone applies its own layout, and Ctrl+Space switches Hebrew/English.
- Verified on the S24 through the ESPKVM: A-K-U-O typed "שלום" in Chrome's search box, and after
  Ctrl+Space, H-I typed "hi".
- Keys are released when the window loses focus.

**Touch with stock firmware (measured on an S24 with ESPKVM v0.76):**

- **Android ignores the KVM's absolute pointer.** It only takes absolute X/Y from a device that
  reports touch contact, and a USB "absolute mouse" doesn't. ESPKVM's absolute pointer (event10)
  never shows up in `dumpsys input`. Only its relative mouse does (CURSOR, POINTER mode).
- So the default **Pointer: tap where you touch** works through the relative mouse:
  1. Each touch-down sends the cursor into the top-left corner.
  2. 20 ms later it jumps to the target in one report.
  3. The drag follows from there.
- Android moves a single report linearly, even with mouse acceleration on: 1 count = 3.065 phone
  pixels on the S24, which is about density/160. Set that in `KvmPixelsPerCount`, and the phone's
  resolution in `KvmPhoneSize`.
- Fast drags are accelerated by Android, so the cursor gets ahead of your finger. Turning mouse
  acceleration off on the phone, where its settings offer it, makes drags exact too.
- PiKVM's relative mouse only takes ±127 per report, so jumps are split up and less exact there.
- Other pointer modes:
  - **absolute:** the KVM's absolute pointer, for PCs and DeX. With DeX set
    `"KvmInputSpace": "frame"`.
  - **trackpad:** tap = click, hold then drag = drag.
- A mouse also works in the KVM window: hover, right-click is Android's Back, and the wheel scrolls.
- **Show performance stats** overlays fps, Mb/s, decode time and input round-trip. ESPKVM also
  reports its own capture lag. ESPKVM only sends frames when the picture changes, so a still
  screen shows 1–2 fps.

**Sound over USB (patched ESPKVM firmware, `phone-touch-mic` branch):**

- The KVM can present a UAC2 USB headset to the phone:
  - speaker: 48 kHz stereo, 1 ms packets
  - mic: 48 kHz mono
- It is off by default. Phone Corner turns it on (`usb_audio`) while "Play the phone's sound" or
  "Microphone" is enabled, and bridges it over `wss://<kvm>/uac`.
- Status on the S24, firmware branch commit 199e1e0 (each mic packet is armed as the previous one
  completes), both directions work:
  - **Phone → laptop:** an MP3 in Chrome played on the laptop.
  - **Laptop → phone:** a 1 kHz test tone (`KvmMicTestTone`) recorded on the phone through its USB
    mic, about 992 packets/s (every host poll served). 20-second recordings had at most a couple of
    2–9 ms blips.
  - **Repeated recordings:** 20+ start/stop cycles in a row, across the mic, voice-communication,
    voice-recognition, unprocessed and camcorder sources, with the speaker starting and stopping
    meanwhile. Each opened and closed in under 0.15 s.
  - **Earlier firmware (before 4261c23):** TinyUSB's 16-event queue overflowed while the mic
    streamed. It dropped a SETUP, and the KVM never answered a control request again. The phone's
    audio service hung and was killed, which made WhatsApp voice notes freeze.
- "Microphone" in the tray menu sets `usb_audio_mic`:
  - Off: the headset is speaker-only, and the phone keeps its own mic for calls.
  - On: the phone records from the laptop mic. The laptop mic opens only while the phone records.
- If the laptop mic is muted, or blocked in Windows' privacy settings, the overlay says "the laptop
  mic is SILENT". That needs exact digital zeros. Noise-suppressing arrays such as Intel Smart Sound
  gate a quiet room down to a sample or two, which is normal and does not trigger it.

**Sound from the phone over HDMI I2S (stock ESPKVM firmware):**

- The TC358743 extracts HDMI audio as I2S, and ESPKVM's firmware can read it and stream it as Opus
  on `/audio`.
- Wiring for a Geekworm C790 and a Waveshare ESP32-P4-ETH:

  | C790 5-pin audio connector | Signal | ESP32-P4-ETH |
  |---|---|---|
  | SCK | BCLK | GPIO 15 |
  | WFS | LRCK / WS | GPIO 16 |
  | SD | data | GPIO 17 |
  | GND | ground | GND pad next to 15–17 |
  | OSCK | MCLK | leave unconnected |

  These are 3.3 V levels, so no level shifter is needed. Check the board's silkscreen before
  soldering; the firmware marks the header table as unverified.
- Then in ESPKVM: Settings → Audio → HDMI audio on, BCLK 15, WS 16, DATA 17.
- Phone Corner doesn't play this stream yet (it needs an Opus decoder).
- Microphone from the laptop to the phone would need a new USB audio interface in the ESPKVM
  firmware.

The keyboard is not forwarded in KVM mode yet. Use the phone's on-screen keyboard.

### PicoKVM / JetKVM (WebRTC)

Luckfox PicoKVM and JetKVM-style devices send H.264 over WebRTC, not MJPEG. For these, Phone Corner
shows the device's own web page in a WebView2 (Edge) control, hides everything but the video and
crops it to the phone. Touches go through the page to the device's USB touchscreen.

1. In the device's web interface, set the mouse input mode to **Touch Screen** (once).
2. In `phone-corner.json` set `"Mode": "kvm"`, `"KvmType": "picokvm"` and
   `"KvmUrl": "http://<device address>"`. Or pick *KVM options → PicoKVM / JetKVM* in the tray menu.

Notes:

- Measured on a PicoKVM (app 0.2.0, system 0.1.10) with a phone playing YouTube: 1920×1080,
  50–60 fps; tap and swipe land where you touch; sound and Hebrew typing work.
- **Delay.** With *Show performance stats* on, the label on the picture reads e.g. `55 fps  41 ms
  1920×1080`. The milliseconds are the time from a frame arriving at this PC until it is on the
  screen (plus half the network round trip); the phone and the KVM's capture and encoding are not
  in it. For the whole chain, open `http://<KVM address>/hive/latency` in the phone's browser (the
  phone must reach the KVM over Wi-Fi) and choose **Measure screen-to-PC delay** in the tray menu.
  The page draws the KVM's clock as a block code on every frame; this program sets its clock to
  the same KVM, reads the code from every frame it shows for 20 seconds, and reports the median
  and the 5–95 % range. It needs hive firmware 24 or newer. The figure runs from the phone
  starting to draw a frame to this PC showing it, so the phone's own screen pipeline is in it and
  the PC monitor's response is not. Measured on a Samsung phone in screen mirroring over a LAN:
  149 ms (148–165).
- **Where the delay is.** With hive firmware 26 or newer the result is also split at the KVM,
  e.g. `screen→PC 157 ms (141–173, 974 frames) = 119 ms phone+KVM, 38 ms network+PC`: the first
  part runs from the phone drawing a frame until the encoded frame leaves the KVM (phone screen
  pipeline, HDMI, capture, encoding), the second from there to this PC's screen.
- **One viewer at a time.** The KVM shows the phone to one viewer. When another one (a browser,
  a second Phone Corner) connects, this window says so and waits; a click on it, or Reconnect
  in the tray menu, takes the phone back. It does not reconnect by itself, because the two
  viewers would then throw each other out every few seconds.
- **Stuck picture.** The page asks the KVM every second whether it has a picture. If the KVM
  stops answering, or answers that it has a picture while no frame arrives for 20 seconds (seen
  after the KVM restarted), the page is loaded again. While the KVM says the phone sends
  nothing, it waits instead.
- **No hold-back.** The browser normally holds frames back to smooth uneven arrival and keeps a
  long hold for minutes after any hiccup (over 100 ms was measured: 231 ms screen-to-PC). The
  picture is asked to play with no hold-back, which is what brought the figure to 149 ms.
- This mode needs the three DLLs that `build.ps1` copies next to the exe (`lib/webview2`, from
  Microsoft's WebView2 SDK) and the WebView2 runtime, which Windows 11 includes. Version 114 or
  newer is recommended. The tray menu says so when it is older; the picture is then laid out in a
  plainer way (tried only by switching the newer parts off in a current browser), and before
  version 102 a KVM on `https://` with its own certificate cannot be accepted. The version is in
  `phone-corner.log`. Update: Microsoft's "Evergreen" WebView2 Runtime installer.
- **Relative mouse mode:** a click on the picture holds the mouse in it. Hold Esc for 3 seconds to
  release it; a short Esc goes to the phone. On an `http://` address this needs hive firmware 34.
- If the device has a password, its login page shows in the window; sign in there once.
- **Sound:** in the device's web interface open the USB status in the bottom bar and pick
  *UAC (USB Audio Card)*. The phone then plays through the KVM and Phone Corner unmutes it
  (tray menu: *Play the phone's sound here*).
- **Typing in Hebrew (or another second language):** the phone gets physical keys, so its own
  keyboard language decides what is typed. Phone Corner follows the PC: when you type a letter in
  the other language it sends Ctrl+Space to the phone first. This assumes the phone has exactly two
  keyboard languages (Gboard). If the two ever get out of step, press Ctrl+Space once yourself.
- **HTTPS:** with TLS turned on in the device (self-signed), use `"KvmUrl": "https://…"`. The first
  certificate seen is pinned in `KvmCertThumbprint`; a different one later is refused. Measured on
  a PicoKVM: no difference in frame rate, CPU load or chip temperature against plain HTTP (the
  video itself is encrypted by WebRTC either way).
- **Sound after HDMI is re-plugged:** Android moves its sound to HDMI, the newest output, and the
  PicoKVM's HDMI audio is not usable. When the picture returns after a gap, Phone Corner asks the
  KVM to re-plug its USB side and then reconnects (about 10 s); the phone then plays through the
  USB sound card again. The phone pauses playback when its sound output changes: press play.
- A phone turned to landscape keeps the window's size, turned on its side.
- `KvmUser`, `KvmPassword`, `KvmPointer` and the microphone option are not used in this mode.

### Cell door controls (PicoKVM)

With `"KvmDoorToken"` set, the toolbar pill also shows the cell's temperature, one padlock
button that shows the door switch (green closed padlock = door shut, amber open padlock = door
open, grey = no reading) and pulses the lock when clicked, and a button for the
cell light's colour. They talk to a small door service on the PicoKVM (`door.sh`, TCP port 7300,
`"KvmDoorPort"`); the token is the content of `/userdata/door/token` on the device and is stored
encrypted after the first run. Hover over the temperature to see why something failed.

In this mode Phone Corner also reloads the device's page by itself when the video has been gone
for a while (for example after the KVM restarted).

### Testing without hardware

`tools/MockKvm.cs` is a fake ESPKVM. It has the same login, MJPEG stream and WebSocket input, and it
draws a red dot wherever the pointer lands.

Build it:

```
csc /target:exe /out:bin\MockKvm.exe /r:System.Drawing.dll /r:System.Core.dll tools\MockKvm.cs
```

Run it:

```
bin\MockKvm.exe http://localhost:8765/ [portrait|landscape]
```

Then set `"Mode": "kvm"` and `"KvmUrl": "http://localhost:8765"`.

## Files

- `src/ScrcpyMode.cs`: finds the phone over adb, runs scrcpy, and keeps its window docked, sized
  and rounded.
- `src/KvmMode.cs`, `KvmSession.cs`, `KvmWindow.cs`, `KvmProtocol.cs`: video, cropping, touch → HID,
  and the ESPKVM/PiKVM wire formats.
- `src/PicoKvmMode.cs`: PicoKVM / JetKVM mode (WebView2 and the script injected into the device's page).
- `src/EscHold.cs`: Esc while the mouse is held in the picture (PicoKVM mode).
- `src/PhoneToolbar.cs`: drag / minimize / close pill, plus the cell door controls.
- `src/DoorClient.cs`: talks to the door service on the PicoKVM.
- `src/Placement.cs`: corner placement and rounded corners.
- `phone-corner.json` (next to the exe): all settings. `phone-corner.log`: diagnostics.
