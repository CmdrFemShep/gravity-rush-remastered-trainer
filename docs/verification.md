# Verification and compatibility

## Release v5.0.0

The release source contains the five original v5 C# files and application manifest unchanged. `Build.ps1` was adapted only to use the repository's `src` directory and an explicit output directory. Clean compilation and comparison with the supplied v5 executable are recorded in [release-validation.json](release-validation.json). Source hashes are in [source-manifest.json](source-manifest.json).

The compiled executable is byte-for-byte equivalent to the supplied v5 executable after normalizing only the compiler's PE timestamp, module GUID, and matching generated private-data type GUID. The comparison covers all remaining code, data, metadata, and embedded resources. The compiler does not produce identical raw build hashes by default.

Release preparation does not launch the trainer, attach to a game process, or change runtime memory. A successful build is not a new gameplay test.

## Existing v5 test record

The supplied development verification recorded these checks on CUSA01113 version 01.00 with [native port v0.1.15](https://github.com/LucaPazienza/gravityrush_pc/releases/tag/v0.1.15):

- Windows .NET Framework x64 compilation succeeded.
- The trainer UI was rendered and the F7 control fit with the existing controls.
- The battleship mission's Lua damage and reignition logic and float32 table layout were examined.
- In a paused mission, the battleship fire damage and reignition step changed from 1 to 0, recovered through the journal, and restored from 0 to 1. Lua numeric type tags were retained.
- Repeated samples kept ship durability at its starting value during the test. Mission counters, fire completion flags, health, gems, and savedata were left unchanged by that check.

F1–F6 were retained from the preceding trainer version; they were not independently exercised during this release preparation. Full battleship mission completion and the later city phase have not been verified.

## Source-enforced checks

- `TrainerEngine.Attach` requires one running `gravityrush-runtime.exe` in a `bin` folder. It validates game signatures and ownership of patched bytes before enabling cheats.
- Health, gravity energy, and high damage use validated memory patches. Recovery records bind changes to a process ID, creation time, and game image base.
- F5 clears the existing gravity restriction flags in the current player object. It is intentionally not an undoable toggle.
- Gem editing accepts only 0–9,999,999 and backs up the located install's `user/savedata` before the first edit of a session.
- `SpecialMoveInput` accepts one explicit runtime SHA-256, validates the input binding, and cancels when gameplay loses focus.
- `BattleshipFreeze` checks the Lua implementation and expected mission constants, requires one unambiguous active mission table, and changes only its owned fire damage and reignition values. It revalidates the mission before restoration.

## Reporting a problem

Include the trainer release version, supported game version, action taken, and visible error text. Never attach savedata, recovery journals, process dumps, or personal file paths. There is no network service or updater in the trainer.
