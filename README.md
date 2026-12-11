# Gravity Rush Remastered Trainer

[**Download v5.0.0 portable ZIP**](https://github.com/CmdrFemShep/gravity-rush-remastered-trainer/releases/download/v5.0.0/GravityRushTrainer-v5.0.0-win-x64.zip) · [Latest release](https://github.com/CmdrFemShep/gravity-rush-remastered-trainer/releases/latest)

A portable Windows trainer for the [LucaPazienza native PC port](https://github.com/LucaPazienza/gravityrush_pc) of **Gravity Rush Remastered, CUSA01113 version 01.00**. The tested port release is [v0.1.15](https://github.com/LucaPazienza/gravityrush_pc/releases/tag/v0.1.15). Release **v5.0.0** packages the v5 trainer and its complete C# source. No game files or saves are included.

| Control | Action |
| --- | --- |
| F1 | Toggle infinite health |
| F2 | Toggle infinite gravity energy |
| F3 | Toggle high damage; scripted boss phases and finishers still apply |
| F4 | Disable toggle cheats and cancel the input shortcut |
| F5 | Unlock gravity powers once; repeat if a checkpoint restricts them |
| F6 | Micro Black Hole input shortcut, after enabling its checkbox |
| F7 | Toggle battleship fire damage and fire reignition freeze |
| Gem editor | Read or set 0–9,999,999 precious gems |

## Run

1. Extract the portable ZIP to a writable folder. Keep the executable in that folder so its recovery journals stay with it.
2. Close any earlier trainer normally. Start the supported game and load gameplay.
3. Open `GravityRushTrainer-v5.exe`, then click **Attach**. Run it at the same permission level as the game.
4. Use the controls above. Hotkeys respond while the game or trainer has focus; F6 requires the game to have focus.
5. Close the trainer normally to restore its toggle changes. F5 is a one-time data edit and is not reversed by F4 or exit. Gem edits can persist when the game saves.

Before the first gem edit in each attached session, the trainer copies the game's `user/savedata` folder to its own `backups` folder. Keep that backup if you want to undo a saved gem edit. The trainer does not patch files on disk.

If the trainer is interrupted while a toggle is active, reopen the same copy to recover its recorded changes. Do not remove recovery journals while the game is running. Keep personal backups, logs, and journals out of bug reports and source commits.

## Battleship mission

Load and pause the burning battleship mission (**Special Forces mission 2**) before enabling F7. Wait for the enabled confirmation before unpausing; scanning may take time. The option freezes the ship's fire damage and the countdown that relights extinguished fires. Active fires remain for you to extinguish. Enable F7 again after restarting or reloading the mission.

## Compatibility and limits

Requires **64-bit Windows and .NET Framework 4.8**. The runtime must be named `bin/gravityrush-runtime.exe`. The trainer checks known game-code signatures before changing memory and rejects conflicting modifications. Other game versions, ports, and runtime builds are not guaranteed compatible.

F6 additionally requires runtime SHA-256 `7af1a5ca49a949635be028c7b890fd096e493c9ef204ffe9b7cc77ff7e61eba8`. A different runtime can still use the other features if their checks pass. Micro Black Hole must already be unlocked, ready, and allowed in the current scene; the shortcut does not bypass its cooldown. Its normal input is left stick toward you plus Triangle, rather than L3.

The prior v5 verification recorded a successful paused battleship enable/recover/disable test. Full mission completion and the later city phase were not verified. This release preparation checked the clean build and source/binary equivalence without launching or attaching to the game. See [verification details](docs/verification.md).

## Build

No NuGet packages, Visual Studio, or game files are needed. In Windows PowerShell, from this repository:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\Build.ps1
```

The executable, README, and license are written to `bin`. To choose another destination:

```powershell
.\Build.ps1 -OutputDirectory C:\Build\GravityRushTrainer
```

The script uses the Windows .NET Framework x64 C# compiler. It compiles the five C# files and application manifest in `src` with optimization enabled. No game process is started by the build.

To inspect the executable without running it:

```powershell
.\tools\Test-Release.ps1
```

The optional `-ReferenceExePath` check compares complete binaries after normalizing only compiler timestamps and module GUIDs. A gameplay-code change fails the comparison.

## License and credits

Trainer source is available under the [MIT license](LICENSE). This license covers the trainer code and documentation, not the game, its assets, or the native PC port. Gravity Rush belongs to its respective rights holders. This project is unofficial and is not affiliated with the game or port developers.
