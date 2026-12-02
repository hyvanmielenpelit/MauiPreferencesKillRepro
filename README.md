# Unpackaged Windows MAUI Preferences lost when the process is killed during Set

Minimal reproduction for a .NET MAUI issue: on unpackaged Windows,
`UnpackagedPreferencesImplementation.Save()` rewrites `preferences.dat` in place with
`File.Create`, so a process that ends during a `Preferences.Set` can leave an empty file.
On the next start, `Load()` catches the `JsonException` and starts with empty preferences,
without any exception or log, and the next `Set` overwrites the unreadable file.

Source at tag 11.0.10: `src/Essentials/src/Preferences/Preferences.windows.cs`.

## What it does

A console app that references only `Microsoft.Maui.Essentials` 11.0.10 and uses
`Preferences.Default`, which on an unpackaged process is MAUI's
`UnpackagedPreferencesImplementation`. Running it starts a driver that, 200 times:

1. starts a child process that makes sure 200 settings exist and then keeps calling
   `Preferences.Set("counter", n)`,
2. kills the child after a random delay of 0-100 ms (`Process.Kill`, i.e. `TerminateProcess`,
   which is what Task Manager, a crash, or a forced shutdown does),
3. reads `preferences.dat` and classifies it as valid JSON, empty, or truncated,
4. if it is not valid, starts another child as a fresh app start, which counts how many of the
   200 settings `Preferences` loaded and then calls `Preferences.Set` once.

Only the kill timing is random, so the number of broken files varies from run to run.

## Requirements

- Windows 10 or 11
- .NET SDK 11.0.100 or later in the 11.0 band (`global.json`)

## Run

Run it from a normal terminal. A process with package identity would use MAUI's packaged
implementation instead, and the repro stops with a message saying so.

```
dotnet run -c Release
```

It takes about a minute. The output also goes to `%TEMP%\maui-preferences-kill-repro.log`.
The settings file is
`%LOCALAPPDATA%\MauiPreferencesKillRepro\MauiPreferencesKillRepro\Settings\preferences.dat`;
the driver deletes that `Settings` folder when it starts.

## Expected

Every kill leaves either the previous or the new contents of `preferences.dat`, and the next
start loads all 200 settings.

## Actual

Some kills leave a 0-byte or truncated `preferences.dat`. The next start loads 0 of 200
settings without an exception, and its first `Set` replaces the file, so nothing of the
previous contents is kept. One run with Microsoft.Maui.Essentials 11.0.10 on Windows 11
(build 26300), with the repeated EMPTY blocks trimmed:

```
[  9] killed mid-run: preferences.dat 0 bytes, EMPTY
      restart: loaded 0 of 200 settings, no exception
      restart: Set("afterRestart", 1) succeeded
      restart exit code 0
      preferences.dat after that Set: 25 bytes, 1 keys; other files in Settings: none
[ 20] killed mid-run: preferences.dat 43240 bytes, valid JSON, 202 keys (valid results are logged every 20th kill)
[...]
[ 98] killed mid-run: preferences.dat 14923 bytes, TRUNCATED
      restart: loaded 0 of 200 settings, no exception
      restart: Set("afterRestart", 1) succeeded
      restart exit code 0
      preferences.dat after that Set: 25 bytes, 1 keys; other files in Settings: none
[...]
SUMMARY: 200 kills: 187 valid, 12 empty (0 bytes), 1 truncated, 0 missing
BUG REPRODUCED: settings were lost without an exception
```

## Files

- `Program.cs`: the driver and both child modes
- `MauiPreferencesKillRepro.csproj`: a console app with one package reference
- `global.json`: pins the .NET 11 SDK
