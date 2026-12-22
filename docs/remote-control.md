<!-- Written by tools/make_docs.py from help/help.json: edit that file, not this one. -->

← [Build maps with an AI assistant](ai-assistant.md) · [How-to contents](README.md) · [Command line jobs (scripts and bots)](cli.md) →

# Use the editor from your phone, tablet or another PC

<b>Remote Control</b> lets you use Rust Build from a web browser on a phone, tablet, laptop or another PC on your network. The browser shows the editor exactly as it is on the PC, and your taps, clicks and keys work as if you were sitting at it — every window, menu and tool, with nothing to install on the other device. The PC stays usable at the same time. It is off until you switch it on, and it always needs a password.

- [Turn it on](#remote-enable)
- [Connect from a phone or tablet](#remote-phone)
- [Connect from another computer](#remote-pc)
- [Encrypted connection (HTTPS)](#remote-https)
- [Safety](#remote-safety)
- [Troubleshooting](#remote-troubleshooting)

<a name="remote-enable"></a>

## Turn it on

<b>Edit</b> ▸ <b>Preferences…</b> ▸ <b>Remote Control</b>

One settings page holds everything: on/off, the password, which network address to use, the port, HTTPS and the safety lists.

1. Open <b>Edit ▸ Preferences…</b> and pick <b>Remote Control</b> on the left.
2. Type a password (6 or more characters) and press <b>Set password</b>. Only a scrambled check value is stored, never the password itself.
3. Tick <b>Turn on Remote Control</b>. The status line turns green and shows the address to open, for example <i>http://192.168.1.20:28180/</i>, with a QR code next to it.
4. If Windows asks whether Rust Build may use the network, allow it on <b>private</b> networks.

| Control | What it does |
| --- | --- |
| Listen on | <i>All network connections</i> (default), one of the PC's addresses, or <i>This computer only</i> |
| Port | 28180 by default; pick another one if a different program already uses it |
| Host name | optional: a name for the PC to show in the address instead of a number, for example <i>my-pc.local</i> |
| Max viewers at once | how many browsers may watch and control at the same time (1–10) |
| Frame rate limit | pictures per second at most (5–30). Lower means less work for the PC and less data; when nothing moves on screen fewer pictures are sent |
| Picture quality | Automatic follows the speed of the connection; Low, Medium or High fix it. Each browser can pick a lower one in its top bar |
| Stay logged in for | after this many hours the browser asks for the password again |
| View only | browsers can watch but not click or type |
| Log everyone out | closes every browser connection at once |

<img src="../help/img/remote_prefs.webp" alt="Edit ▸ Preferences ▸ Remote Control with the address and its QR code">

<sub>Edit ▸ Preferences ▸ Remote Control with the address and its QR code</sub>

<a name="remote-phone"></a>

## Connect from a phone or tablet

The phone or tablet must be on the same network (Wi-Fi) as the PC.

1. Scan the QR code on the settings page with the phone's camera, or type the address shown there into the browser.
2. Type the password and press <b>Connect</b>. The editor appears; turn the phone sideways for a bigger picture.
3. Tap to click, and use the buttons along the bottom (or the right side in landscape) for everything a mouse and keyboard would do.

| Control | What it does |
| --- | --- |
| Tap | left click (tap twice quickly for a double click) |
| Press and hold | right click (or tap <b>R-click</b> first, then tap) |
| Drag with one finger | drag, box select, move sliders and windows |
| Phone upright | the picture fills the screen height, starting at the top left with the menus, at about the editor's own size: drag with two fingers to move around in it (while zoomed in, use <b>Look</b> to turn the camera), <b>Fit</b> shows the whole editor as a strip. Turn the phone sideways for the whole editor at a bigger size |
| Pinch | zoom into the picture to reach small buttons; drag with two fingers to move around in it, <b>Fit</b> shows the whole editor again and <b>Fill</b> fills the screen with it. Switch the <b>Pinch</b> button to <i>camera</i> to send the mouse wheel instead |
| Two fingers drag | look around (like holding the right mouse button) |
| Look | keeps the right mouse button held, so one finger looks around |
| Fly | shows a joystick for W A S D and Up / Down buttons to fly the camera |
| Shift, Ctrl, Alt | stay held until you tap them again, for shortcuts and multi-select with taps |
| Keys | opens the phone keyboard to type into text boxes; Esc, Del and Undo have their own buttons |

> **Tip:** Add the page to your home screen to open it full screen like an app.

> **Tip:** A green note at the bottom right of the editor on the PC shows who is connected; click it to open the settings.

<img src="anim/remote_phone_upright.webp" alt="A phone held upright: log in, the picture fills the screen, two fingers move it, Fit shows the whole editor">

<sub>A phone held upright: log in, the picture fills the screen, two fingers move it, Fit shows the whole editor</sub>

<img src="anim/remote_phone.webp" alt="A phone in landscape: opening a menu, pinching in, Fit to see the whole editor again, flying with the joystick">

<sub>A phone in landscape: opening a menu, pinching in, Fit to see the whole editor again, flying with the joystick</sub>

<img src="../help/img/remote_phone_portrait.webp" alt="A phone held upright: the picture fills the screen (left); Fit shows the whole editor (right)">

<sub>A phone held upright: the picture fills the screen (left); Fit shows the whole editor (right)</sub>

<a name="remote-pc"></a>

## Connect from another computer

Any modern browser works (Chrome, Edge, Firefox, Safari). Mouse, wheel and keyboard go straight to the editor, shortcuts included.

1. Open the address in the browser, type the password, press <b>Connect</b>.
2. Click into the picture and work as usual. <b>Full screen</b> in the top bar hides the browser's own bars.

> **Tip:** A few shortcuts belong to the browser and can't be passed on (for example Ctrl+W, Ctrl+T, Ctrl+N); use the editor's menus for those.

> **Tip:** Windows you moved to another monitor of the PC are not part of the picture: dock them back to use them from the browser.

> **Tip:** Don't minimise the editor on the PC: a minimised window draws nothing to send.

<img src="../help/img/remote_desktop.webp" alt="The editor in a browser on another PC">

<sub>The editor in a browser on another PC</sub>

<a name="remote-https"></a>

## Encrypted connection (HTTPS)

Without HTTPS the picture, your input and the password travel unencrypted, which is fine on your own home network. Turn HTTPS on whenever other people share the network.

1. Easiest: press <b>Make a self-signed certificate</b>. It makes a certificate for this PC and turns <b>Use HTTPS</b> on; the address now starts with <i>https://</i>.
2. The first time each device connects, the browser warns that it doesn't know the certificate: choose <b>Advanced ▸ Continue</b> (or <i>Visit this website</i>). The connection is still encrypted.
3. With your own certificate: tick <b>Use HTTPS</b> and pick the <b>Certificate file</b> — a <i>.pfx</i> / <i>.p12</i> file, or a <i>.pem</i> / <i>.crt</i> file together with its <b>Key file</b> — and fill in the <b>Certificate password</b> if it has one.

> **Tip:** A certificate from a certificate authority for a domain you own (for example from Let's Encrypt) shows no warning; set <b>Host name</b> to that domain.

<a name="remote-safety"></a>

## Safety

Remote Control is made to keep strangers out, but the password is the key: pick a strong one.

| Control | What it does |
| --- | --- |
| Off by default | nothing listens and nothing is sent until you tick <b>Turn on Remote Control</b>; switched off it costs the editor nothing |
| Password required | it can't be turned on without one; setting a new password logs everyone out |
| Wrong passwords | 5 wrong passwords within a minute block that device's address for 15 minutes; each new block doubles the time, up to a day. <b>Blocked addresses</b> lists them with an <b>Unblock</b> button |
| Connection log | every login, wrong password, block and connection with its time and address, on the settings page and in a log file (<b>Open the log file</b>) |
| Logins expire | a login lasts the hours you set; <b>Log out</b> in the browser or <b>Log everyone out</b> on the PC ends it at once |
| You always know | the green note at the bottom right of the editor shows how many browsers are connected and from where |

> **Tip:** Use it on your own network. Never forward the port on your router to the internet unless you use HTTPS and a strong password; a VPN to your home network is the safer way to reach it from outside.

> **Tip:** Use <b>View only</b> to show someone your map without letting them change it.

<a name="remote-troubleshooting"></a>

## Troubleshooting

| Control | What it does |
| --- | --- |
| The page doesn't open | is the phone on the same Wi-Fi as the PC? Is the status line green? Allow Rust Build through the Windows firewall on private networks, and try the number address instead of the host name |
| <i>Could not listen on port 28180</i> | another program uses the port: pick another one |
| <i>Set a password first</i> | type a password and press <b>Set password</b>, then turn it on again |
| <i>Too many wrong passwords</i> | wait, or unblock the address on the PC under <b>Blocked addresses</b> |
| <i>Could not load the certificate</i> | check the file, the key file and the certificate password, or make a self-signed certificate |
| The picture is slow or blurry | set the quality to Low in the browser's top bar, lower the frame rate limit, or move closer to the Wi-Fi router |
| Keys get stuck | switch to another app and back: every held key and button is let go when the page loses focus or disconnects |

---

← [Build maps with an AI assistant](ai-assistant.md) · [How-to contents](README.md) · [Command line jobs (scripts and bots)](cli.md) →
