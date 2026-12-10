# Contributing to Kanso

Thank you for your interest in contributing to Kanso.

## Licensing

All contributions to this repository are licensed under the **GNU General Public License v3.0 or later (GPL-3.0-or-later)**; see [LICENSE](LICENSE) for the full license text. By submitting a pull request or patch, you agree to license your contribution under GPL-3.0-or-later.

## Clean-Room Policy

Kanso is an independent open-source project. When implementing features or fixing bugs:

- Reimplement behavior from public documentation (such as Windows API and shell documentation) and direct observation only.
- Never include decompiled or disassembled code, proprietary binaries, artwork, icons, logos, screenshots, or copywritten text from other desktop organizers or proprietary products.

## Building & Testing

Prerequisites: .NET 9 SDK on Windows.

```powershell
dotnet build Kanso.sln
dotnet test Kanso.sln
```

## Desktop Safety

- Launching `Kanso.exe` interactively hides Windows Explorer's desktop icons while Kanso is running. If you ever need to restore Explorer's icons manually, run:

  ```powershell
  Kanso.exe --restore-icons
  ```

- **Never run the full interactive UI in automated tests.** Tests must stay headless and never modify the live desktop session or hide Explorer's desktop icons.
