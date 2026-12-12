# MyRGB

MyRGB lets you control all the RGB lights in your PC from one app. Your keyboard, mouse,
headset, RAM, fans, graphics card and motherboard can all show the same colors at the same
time, even when they come from different brands. You don't need a separate app for each one.

MyRGB is free and open source. It runs on Windows 10 and 11. It is made by Kyle King at
[Root Labs](https://www.rootlabs.us). Nothing in it is locked behind a payment. If it saves you
from running a handful of brand apps, you can [chip in](#support-myrgb) to keep it going.

It is still in beta (version 0.9.2). Most things work well, but some parts have only been tried
on a few PCs. The [Known limits](#known-limits) section below says which.

![The MyRGB home page](docs/screenshots/02-home.png)

## What it does

**Lights**

- Pick a look and every device follows it. There are over 20 built-in looks, such as Rainbow
  Wave, Ocean, Fire, Starfield and Lava Lamp.
- Some looks react to things: the music you're playing, your graphics card's temperature, or
  your desktop wallpaper.
- Tell MyRGB where each device sits on your desk. A wave of color then moves across them in
  order, from keyboard to mouse to headset.
- Change any look in the Studio, give one device its own colors, and save your own versions.
- Share your looks with other people, and try theirs, on the Community page. This needs a free
  account. Everything else works without one.

**Day to day**

- Close the window and your lights keep going. MyRGB sits in the tray by the clock.
- Turn the lights off, change looks or brightness from the tray, keyboard shortcuts or a
  Stream Deck.
- Have the lights turn off when your PC locks or sleeps, or at night.
- Change looks by time of day, or when you open a certain app or game.
- See the battery level of supported wireless mice and headsets.

**Beyond lights** (all off until you turn them on)

- **Moving wallpapers.** Play an animation, a picture or a video behind your desktop icons.
  Your lights can match it. It pauses while a game or film is full screen.
- **Fans.** See your temperatures and set how fast each fan spins as your PC heats up.
- **Monitor brightness.** Dim or brighten all your screens with one slider, from the app, the
  tray or a Stream Deck. Works with most monitors that let their brightness be set from the PC.

**Replacing other RGB apps**

MyRGB looks for iCUE, G HUB, Synapse, Armoury Crate and similar apps. It tells you whether it
can take over that brand's devices, and what that app does that MyRGB doesn't (for example
mouse DPI or headset sound settings). Then you can decide whether to keep it.

## Supported devices

MyRGB works with close to 1,900 devices, from over a hundred brands. That includes:

- Graphics cards from ASUS, MSI, Gigabyte, EVGA, ASRock and others
- Keyboards, mice and headsets from Razer, Logitech, SteelSeries, HyperX, Corsair and others
- Motherboard lighting and the RGB headers on it (ASUS, MSI, Gigabyte, ASRock)
- RGB RAM
- Fan and LED strip controllers, such as NZXT, Lian Li, Cooler Master and Thermaltake
- Wooting keyboards and keyboards running QMK firmware

Most of this comes from [OpenRGB](https://openrgb.org/devices.html), which comes inside the
MyRGB installer. MyRGB also has its own support for the Corsair Vanguard Pro 96 keyboard.

Is your device missing, or listed but not lighting up? [Open an issue](https://github.com/kylechrisking/MyRGB/issues) with the
device's name. If you know how, add its USB ID too. It helps a lot.

## Install

1. Download `MyRGB-Setup-<version>.exe` from the [Releases](https://github.com/kylechrisking/MyRGB/releases) page.
2. Run it. Windows may show a blue box saying "Windows protected your PC". This is because the
   installer isn't signed with a paid certificate yet. Click **More info**, then
   **Run anyway**.
3. Follow the steps. MyRGB installs for your Windows account only and doesn't ask for
   administrator rights. Everything it needs comes inside the installer.
4. MyRGB opens and shows you around. It starts with Windows from then on, which you can turn off
   in Settings.

When a new version is out, MyRGB tells you on its Home page. One click downloads and installs
it, without any Windows prompts. To remove MyRGB, use **Settings > Apps > Installed
apps** in Windows.

[INSTALL.txt](docs/INSTALL.txt) lists exactly what goes where.

### RAM and some motherboards

Windows only lets programs with administrator rights reach the lights on RAM and some
motherboards. If you have RGB RAM, tick **Enable RAM / SMBus lighting** during setup. Windows
will ask for permission once. You can also run setup again later and tick it then.

### CPU temperatures and motherboard fans

These need administrator rights for the same reason. The Cooling page has a button that sets
this up, with one Windows prompt. Your graphics card's temperatures and fans work without it.

## Before you start

- **Close other RGB apps** like iCUE, G HUB or Armoury Crate, or at least turn off their
  lighting. Two apps controlling the same lights will fight over them, and the colors will
  flicker or jump.
- **If a device is missing**, try **Scan again** on the Devices page. A wireless device that was
  off when MyRGB started turns up this way.

## Known limits

We'd rather you know these up front:

- **Beta.** Expect the odd bug. If something goes wrong, the log is in `%APPDATA%\MyRGB`, and
  an [issue](https://github.com/kylechrisking/MyRGB/issues) with what happened is the best way to get it fixed.
- **Not every listed device has been tried.** The device list comes from OpenRGB. MyRGB has
  only been tested on a small number of real PCs.
- **Windows only.** There is no Mac or Linux version.
- **Lights only, for most devices.** MyRGB doesn't change mouse DPI, macros, or headset sound.
  Keep the brand's own app if you need those, with its lighting turned off.
- **Corsair devices** other than the Vanguard Pro 96 go through OpenRGB, so support varies by
  model.
- **Video wallpapers** have no sound, on purpose. Older graphics cards may need "Use the
  graphics card" turned off in Settings if a video flickers.
- **Fan control** is new. MyRGB hands the fans back to your motherboard when it closes, and
  runs them at full speed from 85 °C, but please keep an eye on your temperatures at first.

## Support MyRGB

MyRGB is free, with nothing locked behind a payment, and it will stay that way. If it's useful
to you and you'd like to help, you can [buy Kyle a coffee](https://buymeacoffee.com/migrvnes).
Support pays for the servers behind preset sync and the community page, and for time to add
more hardware.

If you support with the same email as your MyRGB account, you get a small heart next to the
presets you share, and room to sync and share more presets. That's the only difference.

Telling a friend, or posting a photo of your setup, helps too.

## For developers

You need Windows 10 or later and the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
dotnet build MyRGB.slnx
.\src\MyRGB.App\bin\Debug\net10.0\MyRGB.exe
```

When run from source, MyRGB looks for OpenRGB in `%LOCALAPPDATA%\Programs\OpenRGB`. You can
point it at another copy under Settings > Advanced. Settings, presets and logs are in
`%APPDATA%\MyRGB`.

```powershell
.\tests\MyRGB.Tests\bin\Debug\net10.0\MyRGB.Tests.exe                                # unit and API tests
.\tests\MyRGB.Tests\bin\Debug\net10.0\MyRGB.Tests.exe -explicit only -showLiveOutput  # real hardware
```

The hardware tests change your lights for a moment, then put them back.

There is also a local API at `http://localhost:6743/api` for your own scripts and hotkeys. It
only answers programs on your own PC.

### Where things are

```
src/MyRGB.Core               Colors, devices, effects, presets, layout, render engine
src/MyRGB.Providers.OpenRgb  Talks to OpenRGB
src/MyRGB.Providers.Corsair  MyRGB's own Corsair support
src/MyRGB.Providers.Network  Lights on your home network
src/MyRGB.Hid                USB device access shared by the native drivers
src/MyRGB.Battery            Battery levels for Razer and Logitech
src/MyRGB.Audio              Listens to what's playing, for music looks
src/MyRGB.Sensors            Temperatures and fans
src/MyRGB.Sensors.Helper     The small helper that reaches CPU temperatures and motherboard fans
src/MyRGB.Scripting          Looks that people write themselves
src/MyRGB.Cloud              Accounts, sync and Community
src/MyRGB.Api                Local API (your PC only)
src/MyRGB.App                The app and tray icon
src/MyRGB.StreamDeck         Stream Deck plugin
tests/MyRGB.Tests            Tests
tools/                       Installer, icons, UI screenshots
```

## License

MyRGB is licensed under the [GNU General Public License v3.0 or later](LICENSE).
Copyright © 2026 Root Labs.

The installer includes OpenRGB, which has its own GPL-2.0 license. See
[THIRD-PARTY-NOTICES.txt](tools/installer/THIRD-PARTY-NOTICES.txt). Corsair, iCUE, Razer, Synapse, Logitech, G HUB, ASUS, Armoury Crate,
Elgato and Stream Deck are trademarks of their owners. MyRGB isn't connected to or endorsed by
any of them.
