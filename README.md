# DefinetlyNotUsageMonitor

*(yes, the typo in the name is staying)*

Little Windows 11 side project I built for fun to keep an eye on my AI coding quotas without getting rate-limited out of nowhere. Also syncs over Bluetooth LE to a **Flipper Zero** sitting on my desk because why not.

It doesn't touch passwords, cookies, or auth tokens, and checking usage doesn't burn any prompt quota — it just queries the local CLIs you're already signed into:
- **Codex CLI** (`codex.exe`)
- **Antigravity CLI** (`agy.exe` — tracks both **Gemini** and **Claude & GPT**)

## What's working

- [x] **Desktop app** (WinUI 3 / .NET 9) — Mica window, 5h & weekly quota cards, reset timers, remaining/used toggle, CLI auto-detect + file picker, and Codex browser sign-in
- [x] **Flipper Zero app (BLE)** — live quota sync (`DNU 1`), `Up`/`Down` to switch provider, `Left`/`Right` for remaining/used, `OK` to refresh

## Stuff I still want to add

- [ ] Progress bar & gauge views (just big text cards for now)
- [ ] Always-on-top click-through mini overlay
- [ ] More appearance tweaks (backdrops, opacity, colors, fonts)
- [ ] System tray modes (icon, hover tooltip, or live `%` drawn as the tray icon)
- [ ] Flipper USB serial fallback
- [ ] Localhost JSON endpoint + simple Wi-Fi page to check from a phone

## Building

Needs **Windows 10/11 (x64)** and the **[.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)**. If you want to build the Flipper `.fap` too, have **[`uv`](https://docs.astral.sh/uv/)** installed (`ufbt` runs through it).

```powershell
# Desktop app (Release, x64)
./scripts/build-desktop.ps1

# Flipper Zero app -> outputs scripts/dnu_monitor.fap (or pass -OutputDirectory)
./scripts/bake-flipper.ps1
```

Copy `dnu_monitor.fap` to `apps/Bluetooth/` on your Flipper's SD card, open **DNU Monitor**, and flip the Bluetooth toggle on in the desktop app.

## Repo layout

- `src/` — WinUI 3 desktop app, CLI quota readers, and Flipper BLE output
- `flipper/` — C source for the Flipper Zero `.fap`
- `scripts/` — build helpers

## License

[MIT](LICENSE). Personal hobby project — not affiliated with OpenAI, Google, or Flipper Devices.
