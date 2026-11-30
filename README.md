# FanGuardian Updater
The FanGuardian Updater is a software designed to change the firmware on _FanGuardian Controller_ and _FanGuardian Display_.


<p align="center">
  <img src="img/fagupdater-main.png" alt="FanGuardian Updater" width="50%">
</p>


Both devices are flashed by built-in C# code:
- _FanGuardian Controller_ (ATSAMD21G18): SAM-BA bootloader protocol, see `FanGuardianUpdater/Samd/Samd21Flasher.cs` (replaces [BOSSA](https://github.com/shumatech/BOSSA)).
- _FanGuardian Display_ (ESP32-S3): Espressif serial bootloader protocol, see `FanGuardianUpdater/Esp/Esp32S3Flasher.cs` (replaces [esptool](https://github.com/espressif/esptool)).

# Verifying a release
Releases are built by GitHub Actions from this repository (see `.github/workflows/build.yml`) and carry a signed build provenance attestation. You can verify a downloaded zip with the GitHub CLI:

```
gh attestation verify FanGuardianUpdater-<version>-win-x64.zip --repo SingularityComputers/FanGuardianUpdater
```

# Flashing the firmware

## On the FanGuardian Controller
1. Disconnect FanGuardian from the PowerBoard and from any power source.
2. Connect the controller panel to your computer using USB Type-C cable.
3. Choose the official firmware from the drop-down menu, or select a custom firmware from a folder.
4. Click on "Flash".

## On the FanGuardian Display
1. Disconnect FanGuardian from the PowerBoard and from any power source.
2. Connect the display panel to your computer using USB Type-C cable.
3. Choose the official firmware from the drop-down menu, or select a custom firmware from a folder.
4. Click on "Flash".

The progress of the update process will be displayed at the bottom of the window.

# Contributing
All contributions and feedback are warmly welcomed.


# Licensing
This project is licensed under the GNU GPLv3 License - see the LICENSE file for details. The GNU GPLv3 lets you to do almost anything you want with your project, except distributing closed source versions.





