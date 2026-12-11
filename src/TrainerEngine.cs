using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

public sealed partial class TrainerEngine : IDisposable
{
    private const long HealthOffset = 0x2D2F44;
    private const long GravityOffset = 0x8169A;
    private const long GemPointerOffset = 0x1ED51D8;
    private const long PlayerPointerOffset = 0x1ED5288;
    private const long PlayerVtableOffset = 0x16CA310;
    private const long PowerFlagsOffset = 0x19FC;
    private static readonly byte[] HealthSignature = Hex("8B47208B4F2431D229F00F49D039CA0F4FD185C08957200F9EC0C3");
    // Preserve instruction boundaries in both directions when resuming suspended threads.
    private static readonly Site[] HealthSites = { new Site(HealthOffset, "8957200F9EC0", "894F204031C0") };
    private static readonly Site[] GravitySites = { new Site(GravityOffset, "C5FA1183780A0000", "0F1F840000000000") };
    private static readonly Site[] DamageSites = {
        // The protected-core precheck must see exactly the same damage as subtraction.
        new Site(0x303BE1, "E84A7CFAFF", "B840420F00"),
        new Site(0x303C16, "E8157CFAFF", "B840420F00"),
        new Site(0x2B135A, "E8D1A4FFFF", "B840420F00"),
        // Recognize and restore owned v1 patches; never enable these boss handlers.
        new Site(0x0C8000, "E82B381E00", "B840420F00", false),
        new Site(0x0F298D, "E89E8E1B00", "B840420F00", false)
    };
    private readonly object gate = new object();
    private readonly string appRoot = AppDomain.CurrentDomain.BaseDirectory;
    private IntPtr handle;
    private int processId;
    private long processCreation;
    private long imageBase;
    private string installRoot;
    private string status = "Start the game, then attach.";
    private bool backedUp;
    private bool disposed;

    public bool HealthEnabled { get; private set; }
    public bool GravityEnabled { get; private set; }
    public bool DamageEnabled { get; private set; }
    public int? GemCount { get; private set; }
    public string Status { get { return status; } }
    internal long ImageBase { get { return imageBase; } }
    internal int ProcessId { get { return IsAttached ? processId : 0; } }
    internal long ProcessCreationTime { get { return processCreation; } }
    public bool IsAttached { get { return handle != IntPtr.Zero && Native.WaitForSingleObject(handle, 0) == 258; } }

    private sealed class Site
    {
        internal readonly long Offset;
        internal readonly byte[] Off;
        internal readonly byte[] On;
        internal readonly bool ApplyWhenEnabled;
        internal Site(long offset, string off, string on, bool applyWhenEnabled = true)
        { Offset = offset; Off = Hex(off); On = Hex(on); ApplyWhenEnabled = applyWhenEnabled; }
    }

    private sealed class Change
    {
        internal long Address;
        internal byte[] Expected;
        internal byte[] Replacement;
        internal uint OldProtection;
        internal bool Protected;
        internal bool Attempted;
        internal Change(long address, byte[] expected, byte[] replacement)
        { Address = address; Expected = expected; Replacement = replacement; }
    }

    private sealed class Session
    {
        internal int Pid;
        internal long Creation;
        internal long Base;
        internal bool Health;
        internal bool Gravity;
        internal bool Damage;
    }

    public void Attach()
    {
        lock (gate)
        {
            ThrowIfDisposed();
            if (IsAttached) { RefreshStatus(); return; }
            ReleaseHandle();
            Process[] matches = Process.GetProcessesByName("gravityrush-runtime");
            try
            {
                if (matches.Length == 0) throw new InvalidOperationException("The game is not running. Start Gravity Rush, load your save, then Attach.");
                if (matches.Length != 1) throw new InvalidOperationException("More than one Gravity Rush runtime is running. Close the extra copy, then Attach.");
                processId = matches[0].Id;
                const uint rights = 0x00100000 | 0x1000 | 0x0400 | 0x0010 | 0x0020 | 0x0008 | 0x0800;
                handle = Native.OpenProcess(rights, false, processId);
                if (handle == IntPtr.Zero) throw Win32("Cannot open the game. Run the trainer at the same permission level as the game");
                var path = new StringBuilder(32768);
                uint pathLength = (uint)path.Capacity;
                if (!Native.QueryFullProcessImageName(handle, 0, path, ref pathLength)) throw Win32("Cannot identify the game executable");
                string executable = Path.GetFullPath(path.ToString());
                string bin = Path.GetDirectoryName(executable);
                if (!String.Equals(Path.GetFileName(executable), "gravityrush-runtime.exe", StringComparison.OrdinalIgnoreCase)
                    || !String.Equals(Path.GetFileName(bin), "bin", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("This executable is not the supported bin\\gravityrush-runtime.exe.");
                installRoot = Path.GetDirectoryName(bin);
                long exit, kernel, user;
                if (!Native.GetProcessTimes(handle, out processCreation, out exit, out kernel, out user)) throw Win32("Cannot identify this game session");
                imageBase = FindImageBase();
                Session previous = ReadSession();
                bool owned = previous != null && previous.Pid == processId && previous.Creation == processCreation && previous.Base == imageBase;
                HealthEnabled = ValidateOwnership(HealthSites, owned && previous.Health, "health");
                GravityEnabled = ValidateOwnership(GravitySites, owned && previous.Gravity, "gravity");
                DamageEnabled = ValidateOwnership(DamageSites, owned && previous.Damage, "damage");
                backedUp = false;
                WriteSession(HealthEnabled, GravityEnabled, DamageEnabled);
                RefreshStatus();
            }
            catch
            {
                ReleaseHandle();
                status = "Not attached.";
                throw;
            }
            finally { foreach (Process process in matches) process.Dispose(); }
        }
    }

    private bool ValidateOwnership(Site[] sites, bool allowed, string name)
    {
        bool anyOn = false;
        foreach (Site site in sites)
        {
            byte[] actual = Read(imageBase + site.Offset, site.Off.Length);
            if (Equal(actual, site.On)) anyOn = true;
            else if (!Equal(actual, site.Off)) throw new InvalidOperationException("The " + name + " code does not match the supported game build. No patches were applied.");
        }
        if (anyOn && !allowed) throw new InvalidOperationException("The " + name + " code is already modified by another trainer or mod. Restart the game without that modification, then Attach.");
        return anyOn;
    }

    private long FindImageBase()
    {
        var visited = new HashSet<long>();
        long found = SearchAllocations(0x800000000L, 0x1000000000L, visited);
        if (found != 0) return found;
        found = SearchAllocations(0x10000L, 0x7FFFFFFF0000L, visited);
        if (found == 0) throw new InvalidOperationException("Game code signatures were not found. This trainer supports CUSA01113 01.00; wait until gameplay is loaded and retry.");
        return found;
    }

    private long SearchAllocations(long start, long end, HashSet<long> visited)
    {
        long address = start;
        while (address < end)
        {
            Native.MemoryInfo info;
            if (Native.VirtualQueryEx(handle, new IntPtr(address), out info, new UIntPtr((uint)Marshal.SizeOf(typeof(Native.MemoryInfo)))) == UIntPtr.Zero) break;
            long next;
            try { next = checked(info.BaseAddress + (long)info.RegionSize); }
            catch (OverflowException) { break; }
            if (next <= address) break;
            if (info.State == 0x1000 && info.Type == 0x20000 && info.AllocationBase >= 0x10000 && visited.Add(info.AllocationBase))
            {
                long candidate = info.AllocationBase;
                byte[] actual;
                if (TryRead(candidate + 0x2D2F30, HealthSignature.Length, out actual) && HealthSignatureMatches(actual)
                    && SitesRecognized(candidate, GravitySites) && SitesRecognized(candidate, DamageSites)
                    && PowerSignaturesRecognized(candidate)) return candidate;
            }
            address = next;
        }
        return 0;
    }

    private static bool HealthSignatureMatches(byte[] actual)
    {
        for (int i = 0; i < HealthSignature.Length; i++)
            if (i < 20 || i > 25) { if (actual[i] != HealthSignature[i]) return false; }
        byte[] patch = new byte[6];
        Array.Copy(actual, 20, patch, 0, 6);
        return Equal(patch, HealthSites[0].Off) || Equal(patch, HealthSites[0].On);
    }

    private bool SitesRecognized(long candidate, Site[] sites)
    {
        foreach (Site site in sites)
        {
            byte[] actual;
            if (!TryRead(candidate + site.Offset, site.Off.Length, out actual) || (!Equal(actual, site.Off) && !Equal(actual, site.On))) return false;
        }
        return true;
    }

    private bool PowerSignaturesRecognized(long candidate)
    {
        byte[] actual;
        return TryRead(candidate + 0x7EE19, 7, out actual) && Equal(actual, Hex("41898FFC190000"))
            && TryRead(candidate + 0x12F89D, 7, out actual) && Equal(actual, Hex("488D05E459DA01"));
    }

    public void SetHealth(bool enabled) { SetFeature(0, enabled, HealthSites); }
    public void SetGravity(bool enabled) { SetFeature(1, enabled, GravitySites); }
    public void SetDamage(bool enabled) { SetFeature(2, enabled, DamageSites); }

    private bool GetFlag(int feature) { return feature == 0 ? HealthEnabled : feature == 1 ? GravityEnabled : DamageEnabled; }
    private void SetFlag(int feature, bool value)
    { if (feature == 0) HealthEnabled = value; else if (feature == 1) GravityEnabled = value; else DamageEnabled = value; }

    private void SetFeature(int feature, bool enabled, Site[] sites)
    {
        lock (gate)
        {
            EnsureAttached();
            bool owned = GetFlag(feature);
            if (!owned && !enabled) return;
            var changes = new List<Change>();
            foreach (Site site in sites)
            {
                byte[] actual = Read(imageBase + site.Offset, site.Off.Length);
                bool on = Equal(actual, site.On);
                if (!on && !Equal(actual, site.Off)) throw new InvalidOperationException("Game code changed unexpectedly. Nothing was written; restart the game before using this option.");
                if (on && !owned) throw new InvalidOperationException("This option was modified outside this trainer. Restart the game, then Attach.");
                byte[] target = enabled && site.ApplyWhenEnabled ? site.On : site.Off;
                if (!Equal(actual, target)) changes.Add(new Change(imageBase + site.Offset, actual, target));
            }
            if (changes.Count == 0)
            {
                SetFlag(feature, enabled);
                WriteSession(HealthEnabled, GravityEnabled, DamageEnabled);
                return;
            }
            bool plannedHealth = HealthEnabled || (feature == 0 && enabled);
            bool plannedGravity = GravityEnabled || (feature == 1 && enabled);
            bool plannedDamage = DamageEnabled || (feature == 2 && enabled);
            // Persist ownership before the first instruction write, including interrupted batches.
            WriteSession(plannedHealth, plannedGravity, plannedDamage);
            Exception failure = null;
            try { PatchBatch(changes); }
            catch (Exception ex) { failure = ex; }
            try
            {
                bool attempted = false;
                foreach (Change change in changes) if (change.Attempted) attempted = true;
                // An external writer winning the validation race is never adopted.
                SetFlag(feature, !owned && !attempted ? false : ObserveOwnedSites(sites, owned || enabled));
                WriteSession(HealthEnabled, GravityEnabled, DamageEnabled);
            }
            catch (Exception ex) { failure = Combine(failure, ex); }
            if (failure != null) throw failure;
            RefreshStatus();
        }
    }

    private bool ObserveOwnedSites(Site[] sites, bool assumeOwned)
    {
        bool anyOn = false;
        foreach (Site site in sites)
        {
            byte[] actual;
            if (!TryRead(imageBase + site.Offset, site.Off.Length, out actual)) return assumeOwned;
            if (Equal(actual, site.On)) anyOn = true;
            else if (!Equal(actual, site.Off)) return assumeOwned;
        }
        return anyOn;
    }

    internal byte[] Read(long address, int length)
    {
        EnsureAttached();
        byte[] bytes;
        if (!TryRead(address, length, out bytes)) throw Win32("Cannot read game memory");
        return bytes;
    }

    private bool TryRead(long address, int length, out byte[] bytes)
    {
        bytes = new byte[length];
        if (address < 0x10000 || length < 1 || length > 16777216) return false;
        UIntPtr read;
        return Native.ReadProcessMemory(handle, new IntPtr(address), bytes, new UIntPtr((uint)length), out read) && read.ToUInt64() == (ulong)length;
    }

    internal void WriteData(long address, byte[] bytes)
    {
        EnsureAttached();
        CheckWritable(address, bytes.Length);
        WriteExact(address, bytes);
        if (!Equal(Read(address, bytes.Length), bytes)) throw new InvalidOperationException("The game memory write could not be verified.");
    }

    internal void InputDataPatch(long address, byte[] expected, byte[] replacement)
    {
        lock (gate)
        {
            EnsureAttached();
            if (expected == null || replacement == null || expected.Length != 24 || replacement.Length != 24)
                throw new ArgumentException("The native input state must contain exactly 24 known bytes.");
            CheckWritable(address, 24);
            int suspendStatus = Native.NtSuspendProcess(handle);
            if (suspendStatus < 0) throw NtError("Cannot pause the game to update shortcut input", suspendStatus);
            Exception failure = null;
            bool attempted = false;
            try
            {
                CheckWritable(address, 24);
                if (!Equal(Read(address, 24), expected))
                    throw new InvalidOperationException("The native input state changed unexpectedly. No shortcut input was written.");
                attempted = true;
                WriteExact(address, replacement);
                if (!Equal(Read(address, 24), replacement))
                    throw new InvalidOperationException("Shortcut input could not be verified; restoring its previous state.");
            }
            catch (Exception ex)
            {
                failure = ex;
                if (attempted)
                {
                    try
                    {
                        WriteExact(address, expected);
                        if (!Equal(Read(address, 24), expected))
                            throw new InvalidOperationException("Shortcut input rollback could not be verified.");
                    }
                    catch (Exception rollback) { failure = Combine(failure, rollback); }
                }
            }
            finally
            {
                int resumeStatus = Native.NtResumeProcess(handle);
                if (resumeStatus < 0) failure = Combine(failure, NtError("The game could not be resumed", resumeStatus));
            }
            if (failure != null) throw failure;
        }
    }

    private void WriteExact(long address, byte[] bytes)
    {
        UIntPtr written;
        if (!Native.WriteProcessMemory(handle, new IntPtr(address), bytes, new UIntPtr((uint)bytes.Length), out written) || written.ToUInt64() != (ulong)bytes.Length)
            throw Win32("Cannot write game memory");
    }

    internal void PatchAt(long address, byte[] expected, byte[] replacement)
    {
        lock (gate) { PatchBatch(new List<Change> { new Change(address, expected, replacement) }); }
    }

    private void PatchBatch(List<Change> changes)
    {
        EnsureAttached();
        foreach (Change change in changes)
            if (change.Expected == null || change.Replacement == null || change.Expected.Length == 0 || change.Expected.Length != change.Replacement.Length)
                throw new ArgumentException("A patch must replace an equal number of known bytes.");
        int suspendStatus = Native.NtSuspendProcess(handle);
        if (suspendStatus < 0) throw NtError("Cannot pause the game for the patch", suspendStatus);
        Exception failure = null;
        try
        {
            // Validate every site while the process is stopped, before changing any site.
            foreach (Change change in changes)
                if (!Equal(Read(change.Address, change.Expected.Length), change.Expected))
                    throw new InvalidOperationException("Patch validation failed at 0x" + change.Address.ToString("X") + ". Nothing was written.");
            foreach (Change change in changes)
            {
                if (!Native.VirtualProtectEx(handle, new IntPtr(change.Address), new UIntPtr((uint)change.Expected.Length), 0x40, out change.OldProtection))
                    throw Win32("Cannot unlock the game code page");
                change.Protected = true;
            }
            foreach (Change change in changes)
            {
                change.Attempted = true;
                WriteExact(change.Address, change.Replacement);
            }
            foreach (Change change in changes)
            {
                if (!Native.FlushInstructionCache(handle, new IntPtr(change.Address), new UIntPtr((uint)change.Replacement.Length))) throw Win32("Cannot refresh the game instruction cache");
                if (!Equal(Read(change.Address, change.Replacement.Length), change.Replacement)) throw new InvalidOperationException("Patch readback failed; restoring the previous bytes.");
            }
        }
        catch (Exception ex)
        {
            failure = ex;
            // A failed batch restores every attempted site before the process resumes.
            for (int i = changes.Count - 1; i >= 0; i--)
            {
                Change change = changes[i];
                if (!change.Attempted) continue;
                try
                {
                    WriteExact(change.Address, change.Expected);
                    if (!Native.FlushInstructionCache(handle, new IntPtr(change.Address), new UIntPtr((uint)change.Expected.Length))) throw Win32("Cannot refresh the restored instruction cache");
                    if (!Equal(Read(change.Address, change.Expected.Length), change.Expected)) throw new InvalidOperationException("Rollback readback failed.");
                }
                catch (Exception rollback) { failure = Combine(failure, rollback); }
            }
        }
        finally
        {
            for (int i = changes.Count - 1; i >= 0; i--)
            {
                Change change = changes[i];
                if (!change.Protected) continue;
                uint ignored;
                if (!Native.VirtualProtectEx(handle, new IntPtr(change.Address), new UIntPtr((uint)change.Expected.Length), change.OldProtection, out ignored))
                    failure = Combine(failure, Win32("Cannot restore the code page protection"));
            }
            int resumeStatus = Native.NtResumeProcess(handle);
            if (resumeStatus < 0) failure = Combine(failure, NtError("The game could not be resumed", resumeStatus));
        }
        if (failure != null) throw failure;
    }

    private long GetGemAddress(out int current)
    {
        long address = BitConverter.ToInt64(Read(imageBase + GemPointerOffset, 8), 0);
        if (address < 0x10000 || (address & 3) != 0) throw new InvalidOperationException("Gem data is not available yet. Load your save and return to gameplay.");
        CheckWritable(address, 4);
        current = BitConverter.ToInt32(Read(address, 4), 0);
        if (current < 0 || current > 99999999) throw new InvalidOperationException("The current gem value is outside the expected range. No gems were changed.");
        return address;
    }

    private void CheckWritable(long address, int length)
    {
        if (address < 0x10000 || length <= 0) throw new InvalidOperationException("Invalid game data address.");
        Native.MemoryInfo info;
        if (Native.VirtualQueryEx(handle, new IntPtr(address), out info, new UIntPtr((uint)Marshal.SizeOf(typeof(Native.MemoryInfo)))) == UIntPtr.Zero)
            throw Win32("Cannot inspect the game data address");
        uint access = info.Protect & 0xFF;
        if (info.State != 0x1000 || (info.Protect & 0x100) != 0 || (access != 0x04 && access != 0x08 && access != 0x40 && access != 0x80)
            || address < info.BaseAddress || (ulong)(address - info.BaseAddress) + (ulong)length > info.RegionSize)
            throw new InvalidOperationException("The game data address is not a readable, writable region. Nothing was changed.");
    }

    private long ResolvePowerPlayer()
    {
        long player = BitConverter.ToInt64(Read(imageBase + PlayerPointerOffset, 8), 0);
        if (player < 0x10000 || (player & 7) != 0)
            throw new InvalidOperationException("Kat's player data is not available. Return to gameplay, then press F5.");
        if (BitConverter.ToInt64(Read(player, 8), 0) != imageBase + PlayerVtableOffset)
            throw new InvalidOperationException("The current player object is not the verified Kat object. No powers were changed.");
        if (BitConverter.ToInt32(Read(player + 0x240, 4), 0) < 3)
            throw new InvalidOperationException("Kat is not ready for gameplay yet. Try F5 after loading finishes.");
        CheckWritable(player + PowerFlagsOffset, 4);
        return player;
    }

    public void UnlockGravityPowers()
    {
        lock (gate)
        {
            EnsureAttached();
            if (!PowerSignaturesRecognized(imageBase))
                throw new InvalidOperationException("Gravity-power code no longer matches the verified game build. No powers were changed.");
            ResolvePowerPlayer();
            int suspendStatus = Native.NtSuspendProcess(handle);
            if (suspendStatus < 0) throw NtError("Cannot pause the game to unlock gravity powers", suspendStatus);
            Exception failure = null;
            long flagsAddress = 0;
            uint original = 0;
            uint changed = 0;
            bool attempted = false;
            try
            {
                if (!PowerSignaturesRecognized(imageBase))
                    throw new InvalidOperationException("Gravity-power code changed before the unlock. No powers were changed.");
                long player = ResolvePowerPlayer();
                flagsAddress = player + PowerFlagsOffset;
                original = BitConverter.ToUInt32(Read(flagsAddress, 4), 0);
                changed = original & ~0xA0U;
                if (changed != original)
                {
                    attempted = true;
                    WriteData(flagsAddress, BitConverter.GetBytes(changed));
                }
            }
            catch (Exception ex)
            {
                failure = ex;
                if (attempted)
                {
                    try { WriteData(flagsAddress, BitConverter.GetBytes(original)); }
                    catch (Exception rollback) { failure = Combine(failure, rollback); }
                }
            }
            finally
            {
                int resumeStatus = Native.NtResumeProcess(handle);
                if (resumeStatus < 0) failure = Combine(failure, NtError("The game could not be resumed", resumeStatus));
            }
            // This is a one-time data edit. Record it without turning a log failure
            // into a failed gameplay action or reapplying stale flags on close.
            try
            {
                string entry = DateTime.UtcNow.ToString("o") + " PID=" + processId.ToString(CultureInfo.InvariantCulture)
                    + " original=0x" + original.ToString("X8") + " new=0x" + changed.ToString("X8")
                    + (failure == null ? (attempted ? " applied" : " already unlocked") : " failed; check current state") + Environment.NewLine;
                File.AppendAllText(Path.Combine(appRoot, "power-unlocks.log"), entry, Encoding.UTF8);
            }
            catch { }
            if (failure != null) throw failure;
        }
    }

    public void SetGems(int value)
    {
        lock (gate)
        {
            EnsureAttached();
            if (value < 0 || value > 9999999) throw new ArgumentOutOfRangeException("value", "Use a gem count from 0 to 9,999,999.");
            int before;
            GetGemAddress(out before);
            if (!backedUp) BackupSaves();
            int suspendStatus = Native.NtSuspendProcess(handle);
            if (suspendStatus < 0) throw NtError("Cannot pause the game to change gems", suspendStatus);
            Exception failure = null;
            long address = 0;
            bool attempted = false;
            try
            {
                address = GetGemAddress(out before); // Re-resolve after backup and after stopping the game.
                File.AppendAllText(Path.Combine(appRoot, "gem-changes.log"), DateTime.UtcNow.ToString("o") + " requested old=" + before.ToString(CultureInfo.InvariantCulture) + " new=" + value.ToString(CultureInfo.InvariantCulture) + Environment.NewLine, Encoding.UTF8);
                attempted = true;
                WriteData(address, BitConverter.GetBytes(value));
            }
            catch (Exception ex)
            {
                failure = ex;
                if (attempted)
                {
                    try { WriteData(address, BitConverter.GetBytes(before)); }
                    catch (Exception rollback) { failure = Combine(failure, rollback); }
                }
            }
            finally
            {
                int resumeStatus = Native.NtResumeProcess(handle);
                if (resumeStatus < 0) failure = Combine(failure, NtError("The game could not be resumed", resumeStatus));
            }
            try
            {
                File.AppendAllText(Path.Combine(appRoot, "gem-changes.log"), DateTime.UtcNow.ToString("o") + (failure == null ? " applied" : " failed; check current value") + Environment.NewLine, Encoding.UTF8);
            }
            catch (Exception audit) { failure = Combine(failure, new IOException("Gem audit could not be saved. Check the current gem count.", audit)); }
            RefreshStatus();
            if (failure != null) throw failure;
        }
    }

    private void BackupSaves()
    {
        string source = Path.Combine(installRoot, "user", "savedata");
        if (!Directory.Exists(source)) throw new DirectoryNotFoundException("The savedata folder could not be found. Load and save the game before editing gems.");
        string backup = Path.Combine(appRoot, "backups", DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture));
        CopySaveDirectory(source, backup);
        File.WriteAllText(Path.Combine(backup, "backup-info.txt"), "Gravity Rush save backup made before this trainer session's first gem edit." + Environment.NewLine + DateTime.UtcNow.ToString("o") + Environment.NewLine, Encoding.UTF8);
        backedUp = true;
    }

    private static void CopySaveDirectory(string source, string destination)
    {
        if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0) throw new IOException("Save backup stopped at a linked directory. No gems were changed.");
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.GetFiles(source))
        {
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) throw new IOException("Save backup stopped at a linked file. No gems were changed.");
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), false);
        }
        foreach (string directory in Directory.GetDirectories(source)) CopySaveDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
    }

    public void RefreshStatus()
    {
        lock (gate)
        {
            if (!IsAttached)
            {
                if (handle != IntPtr.Zero) { ReleaseHandle(); status = "The game closed. Start it again, then Attach."; }
                return;
            }
            status = "Attached to Gravity Rush  /  PID " + processId.ToString(CultureInfo.InvariantCulture) + "\nCUSA01113 01.00  /  verified game code";
            try { int value; GetGemAddress(out value); GemCount = value; }
            catch { GemCount = null; }
        }
    }

    public void DisableAll()
    {
        lock (gate)
        {
            if (!IsAttached) { ReleaseHandle(); return; }
            Exception failure = null;
            try { SetDamage(false); } catch (Exception ex) { failure = Combine(failure, ex); }
            try { SetGravity(false); } catch (Exception ex) { failure = Combine(failure, ex); }
            try { SetHealth(false); } catch (Exception ex) { failure = Combine(failure, ex); }
            if (failure != null) throw failure;
        }
    }

    private string SessionPath { get { return Path.Combine(appRoot, "trainer-session.txt"); } }
    private Session ReadSession()
    {
        if (!File.Exists(SessionPath)) return null;
        try
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string line in File.ReadAllLines(SessionPath)) { int equals = line.IndexOf('='); if (equals > 0) values[line.Substring(0, equals)] = line.Substring(equals + 1); }
            if (values["Format"] != "1") return null;
            return new Session { Pid = Int32.Parse(values["Pid"], CultureInfo.InvariantCulture), Creation = Int64.Parse(values["Creation"], CultureInfo.InvariantCulture), Base = Int64.Parse(values["Base"], CultureInfo.InvariantCulture), Health = values["Health"] == "1", Gravity = values["Gravity"] == "1", Damage = values["Damage"] == "1" };
        }
        catch { return null; }
    }

    private void WriteSession(bool health, bool gravity, bool damage)
    {
        if (!health && !gravity && !damage)
        {
            if (File.Exists(SessionPath)) File.Delete(SessionPath);
            return;
        }
        string text = "Format=1\r\nPid=" + processId.ToString(CultureInfo.InvariantCulture) + "\r\nCreation=" + processCreation.ToString(CultureInfo.InvariantCulture) + "\r\nBase=" + imageBase.ToString(CultureInfo.InvariantCulture)
            + "\r\nHealth=" + (health ? "1" : "0") + "\r\nGravity=" + (gravity ? "1" : "0") + "\r\nDamage=" + (damage ? "1" : "0") + "\r\n";
        string temporary = SessionPath + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(true);
        }
        if (File.Exists(SessionPath)) File.Replace(temporary, SessionPath, null);
        else File.Move(temporary, SessionPath);
    }

    private void EnsureAttached()
    {
        ThrowIfDisposed();
        if (!IsAttached) throw new InvalidOperationException("The game is not attached or has closed. Start it, then Attach.");
    }
    private void ThrowIfDisposed() { if (disposed) throw new ObjectDisposedException("TrainerEngine"); }
    private void ReleaseHandle()
    {
        if (handle != IntPtr.Zero) { Native.CloseHandle(handle); handle = IntPtr.Zero; }
        HealthEnabled = GravityEnabled = DamageEnabled = false;
        GemCount = null;
        imageBase = 0;
        backedUp = false;
    }
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            bool attachedBeforeRestore = IsAttached;
            DisableAll();
            // Only a verified restoration (or an exited process) releases the handle.
            // A failed Attach has no ownership authority over an existing journal.
            if (attachedBeforeRestore) WriteSession(false, false, false);
            ReleaseHandle();
            disposed = true;
        }
    }

    private static byte[] Hex(string text)
    {
        var bytes = new byte[text.Length / 2];
        for (int i = 0; i < bytes.Length; i++) bytes[i] = Byte.Parse(text.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return bytes;
    }
    private static bool Equal(byte[] left, byte[] right)
    {
        if (left.Length != right.Length) return false;
        for (int i = 0; i < left.Length; i++) if (left[i] != right[i]) return false;
        return true;
    }
    private static Exception Combine(Exception first, Exception second) { return first == null ? second : new InvalidOperationException(first.Message + " " + second.Message, first); }
    private static Exception Win32(string message) { int code = Marshal.GetLastWin32Error(); return new Win32Exception(code, message + " (" + code.ToString(CultureInfo.InvariantCulture) + ")."); }
    private static Exception NtError(string message, int code) { return new InvalidOperationException(message + " (NTSTATUS 0x" + ((uint)code).ToString("X8") + ")."); }

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct MemoryInfo
        {
            internal long BaseAddress;
            internal long AllocationBase;
            internal uint AllocationProtect;
            internal uint Alignment1;
            internal ulong RegionSize;
            internal uint State;
            internal uint Protect;
            internal uint Type;
            internal uint Alignment2;
        }
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] internal static extern bool QueryFullProcessImageName(IntPtr handle, uint flags, StringBuilder path, ref uint length);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool GetProcessTimes(IntPtr handle, out long creation, out long exit, out long kernel, out long user);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern UIntPtr VirtualQueryEx(IntPtr handle, IntPtr address, out MemoryInfo info, UIntPtr length);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool ReadProcessMemory(IntPtr handle, IntPtr address, [Out] byte[] bytes, UIntPtr length, out UIntPtr read);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool WriteProcessMemory(IntPtr handle, IntPtr address, byte[] bytes, UIntPtr length, out UIntPtr written);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool VirtualProtectEx(IntPtr handle, IntPtr address, UIntPtr size, uint protection, out uint previous);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool FlushInstructionCache(IntPtr handle, IntPtr address, UIntPtr size);
        [DllImport("ntdll.dll")] internal static extern int NtSuspendProcess(IntPtr handle);
        [DllImport("ntdll.dll")] internal static extern int NtResumeProcess(IntPtr handle);
    }
}

