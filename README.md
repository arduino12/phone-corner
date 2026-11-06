# Phone Corner

Your Android phone's screen in the bottom-right corner of your Windows laptop: a borderless window with
rounded corners that sits above the taskbar. Touch it on the laptop's touchscreen and the phone reacts.

Two ways to connect:

| Mode | Needs on the phone | Video | Touch | Delay |
|---|---|---|---|---|
| **ADB** (default) | Developer options → USB debugging (once) | [scrcpy](https://github.com/Genymobile/scrcpy), H.264, up to 60 fps | Real multi-touch | Lowest (~35–70 ms) |
| **KVM** | Nothing (no developer mode) | ESPKVM / PiKVM HDMI capture, MJPEG | USB mouse (the phone sees a mouse, not a finger) | Higher; see the stats overlay |

## Run

1. Install scrcpy once: `winget install --exact Genymobile.scrcpy`
2. Build: `powershell -ExecutionPolicy Bypass -File build.ps1` (uses the C# compiler that ships with
   Windows; no SDK needed). Output: `bin\PhoneCorner.exe`.
3. Plug the phone in by USB with USB debugging on, then start `bin\PhoneCorner.exe`.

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

- The app finds the phone inside the 1920×1080 HDMI picture (black bars left and right in
  portrait, top and bottom in landscape) and crops to it. Set `KvmPhoneAspect` (short side / long
  side) for phones other than the S24.
- Touches go out as absolute USB-mouse events over the KVM's WebSocket.
  - ESPKVM: binary `/ws`, range 0..32767.
  - PiKVM: binary `/api/ws`, range -32768..32767.
- If the phone moves the cursor like a trackpad instead of jumping to your finger, switch
  **KVM options → Pointer: relative (trackpad)**. In that mode tap = click, hold then drag = drag.
- If the pointer lands in the wrong place under Samsung DeX, set `"KvmInputSpace": "frame"`.
- A mouse also works in the KVM window: hover, right-click is Android's Back, and the wheel scrolls.
- **Show performance stats** overlays fps, Mb/s, decode time and input round-trip. ESPKVM also
  reports its own capture lag.

The keyboard is not forwarded in KVM mode yet. Use the phone's on-screen keyboard.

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
- `src/PhoneToolbar.cs`: drag / minimize / close pill.
- `src/Placement.cs`: corner placement and rounded corners.
- `phone-corner.json` (next to the exe): all settings. `phone-corner.log`: diagnostics.
