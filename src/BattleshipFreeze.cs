using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

public sealed class BattleshipFreeze : IDisposable
{
    private readonly TrainerEngine engine;
    private readonly object gate = new object();
    private readonly string journalPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "battleship-freeze-session.txt");
    private State owned;
    private bool disposed;
    public bool Enabled { get; private set; }
    public string Status { get; private set; }

    private sealed class State
    {
        internal int Pid;
        internal long Creation, ImageBase, ShipGlobal, ShipTable, FireGlobal, FireTable, Damage, FireStep;
        internal float DamageBefore = 1, FireStepBefore = 1;
    }
    private sealed class Field
    {
        internal long Address, Pointer;
        internal int Type;
        internal float Number;
    }
    private sealed class MissionReadException : InvalidOperationException
    {
        internal MissionReadException(Exception cause) : base("Mission data is temporarily unreadable; its recovery journal was kept.", cause) { }
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryInfo
    {
        internal long BaseAddress, AllocationBase;
        internal uint AllocationProtect, Alignment1;
        internal ulong RegionSize;
        internal uint State, Protect, Type, Alignment2;
    }
    private struct Region { internal long Start, Length; }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint rights, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern UIntPtr VirtualQueryEx(IntPtr handle, IntPtr address, out MemoryInfo info, UIntPtr size);

    public BattleshipFreeze(TrainerEngine engine)
    {
        if (engine == null) throw new ArgumentNullException("engine");
        this.engine = engine;
        Status = "Load the battleship fire mission to freeze its durability and fire reignition.";
    }

    public void Enable() { SetEnabled(true); }
    public void Disable() { SetEnabled(false); }

    public void SetEnabled(bool enabled)
    {
        lock (gate)
        {
            if (disposed) throw new ObjectDisposedException("BattleshipFreeze");
            if (!engine.IsAttached) throw new InvalidOperationException("Attach to the game first.");
            VerifyLuaBuild();
            if (!enabled) { Restore(); return; }
            if (owned == null && File.Exists(journalPath)) Recover();
            State state = owned ?? FindMission();
            float damage, fireStep;
            Validate(state, out damage, out fireStep);
            bool previousOwner = owned != null;
            if ((!previousOwner && (damage != 1 || fireStep != 1))
                || (previousOwner && ((damage != 0 && damage != state.DamageBefore) || (fireStep != 0 && fireStep != state.FireStepBefore))))
                throw new InvalidOperationException("Battleship values are already changed by another trainer or mod. No values were written.");
            SaveJournal(state); // Ownership survives an interruption before or during the batch.
            owned = state;
            try
            {
                engine.DataBatchPatch(new long[] { state.Damage, state.FireStep },
                    new byte[][] { BitConverter.GetBytes(damage), BitConverter.GetBytes(fireStep) },
                    new byte[][] { BitConverter.GetBytes(0F), BitConverter.GetBytes(0F) },
                    delegate { float a, b; Validate(state, out a, out b); });
                Enabled = true;
                Status = "Battleship durability frozen; extinguished fires stay out. Gameplay continues normally.";
            }
            catch
            {
                // Retain the journal until a refresh can prove whether a write survived.
                try { Refresh(); } catch { }
                throw;
            }
        }
    }

    public void Recover()
    {
        lock (gate)
        {
            if (disposed) throw new ObjectDisposedException("BattleshipFreeze");
            if (!File.Exists(journalPath)) return;
            State state = ReadJournal();
            if (!SameProcess(state)) { DeleteJournal(); return; }
            VerifyLuaBuild();
            float damage, step;
            try { Validate(state, out damage, out step); }
            catch (MissionReadException) { throw; }
            catch (InvalidOperationException)
            {
                DeleteJournal();
                Status = "The previous battleship mission ended; its freeze was cleared.";
                return;
            }
            owned = state;
            if (damage == state.DamageBefore && step == state.FireStepBefore) { ClearOwnership(); return; }
            Enabled = damage == 0 || step == 0;
            Status = damage == 0 && step == 0 ? "Recovered the active battleship freeze." : "Recovered a partial freeze; disable it to restore owned values.";
        }
    }

    public void Refresh()
    {
        lock (gate)
        {
            if (owned == null) return;
            if (!SameProcess(owned)) { ClearOwnership(); Status = "Battleship freeze cleared after the game session ended."; return; }
            float damage, step;
            try { Validate(owned, out damage, out step); }
            catch (MissionReadException) { throw; }
            catch (InvalidOperationException)
            {
                ClearOwnership();
                Status = "Battleship mission changed; enable the freeze again after loading its checkpoint.";
                return;
            }
            Enabled = damage == 0 || step == 0;
            if (!Enabled) { ClearOwnership(); Status = "The game or another tool restored the battleship values."; }
            else if (damage != 0 || step != 0) Status = "Battleship values changed; disable to restore the remaining owned freeze.";
        }
    }

    private void Restore()
    {
        if (owned == null) { Enabled = false; return; }
        State state = owned;
        if (!SameProcess(state)) { ClearOwnership(); return; }
        float damage, step;
        try { Validate(state, out damage, out step); }
        catch (MissionReadException) { throw; }
        catch (InvalidOperationException) { ClearOwnership(); Status = "Mission changed; no stale mission memory was written."; return; }
        var addresses = new List<long>();
        var before = new List<byte[]>();
        var after = new List<byte[]>();
        if (damage == 0) { addresses.Add(state.Damage); before.Add(BitConverter.GetBytes(0F)); after.Add(BitConverter.GetBytes(state.DamageBefore)); }
        if (step == 0) { addresses.Add(state.FireStep); before.Add(BitConverter.GetBytes(0F)); after.Add(BitConverter.GetBytes(state.FireStepBefore)); }
        if (addresses.Count != 0)
            engine.DataBatchPatch(addresses.ToArray(), before.ToArray(), after.ToArray(),
                delegate { float a, b; Validate(state, out a, out b); });
        ClearOwnership();
        Status = (damage == 0 || damage == state.DamageBefore) && (step == 0 || step == state.FireStepBefore)
            ? "Battleship freeze off; normal durability loss and fire reignition restored."
            : "Owned battleship freeze restored; values changed by another tool were preserved.";
    }

    private bool SameProcess(State state)
    {
        return state != null && engine.IsAttached && engine.ProcessId == state.Pid
            && engine.ProcessCreationTime == state.Creation && engine.ImageBase == state.ImageBase;
    }

    private void VerifyLuaBuild()
    {
        byte[] expected = Hex("8A4F0BB801000000D3E0FFC823460C4863C0488D048048C1E00348034720");
        if (!Equal(engine.Read(engine.ImageBase + 0xD6C0E0, expected.Length), expected))
            throw new InvalidOperationException("Lua table code does not match this mission freeze's supported game build. Nothing was written.");
    }

    private void Validate(State state, out float damage, out float step)
    {
        if (!SameProcess(state)) throw new InvalidOperationException("The battleship game session changed.");
        ValidateGlobal(state.ShipGlobal, "bship_data", state.ShipTable);
        ValidateGlobal(state.FireGlobal, "fire_data", state.FireTable);
        Dictionary<string, Field> ship = ReadTable(state.ShipTable);
        Dictionary<string, Field> fire = ReadTable(state.FireTable);
        RequireNumber(ship, "hp_max", 25000);
        RequireNumber(ship, "damage_resist", 10);
        RequireNumber(ship, "bonus_time_max", 600);
        float hp = Number(ship, "hp");
        if (Single.IsNaN(hp) || hp <= 0 || hp > 25000) throw new InvalidOperationException("The battleship is not active or has already failed. Reload its checkpoint.");
        RequireNumber(fire, "bship_fire_max", 5);
        RequireNumber(fire, "city_fire_max", 5);
        RequireNumber(fire, "fire_nonactive_max_time", 4500);
        Field damageField = GetField(ship, "damage", 3);
        Field stepField = GetField(fire, "fire_sub_time_point", 3);
        if (damageField.Address != state.Damage || stepField.Address != state.FireStep)
            throw new InvalidOperationException("The mission table moved. Reload its checkpoint before enabling the freeze again.");
        damage = damageField.Number;
        step = stepField.Number;
        if (Single.IsNaN(damage) || Single.IsInfinity(damage) || Single.IsNaN(step) || Single.IsInfinity(step))
            throw new InvalidOperationException("Mission values are invalid. Nothing was written.");
    }

    private void ValidateGlobal(long node, string name, long table)
    {
        byte[] raw = Read(node, 40);
        if (BitConverter.ToInt32(raw, 8) != 5 || BitConverter.ToInt32(raw, 24) != 4
            || BitConverter.ToInt64(raw, 0) != table || ReadString(BitConverter.ToInt64(raw, 16)) != name)
            throw new InvalidOperationException("The battleship mission's Lua globals changed.");
    }

    private State FindMission()
    {
        List<Region> regions = Regions();
        var strings = new Dictionary<long, string>();
        Scan(regions, delegate(long address, byte[] bytes)
        {
            foreach (string name in new string[] { "bship_data", "fire_data" })
            {
                byte[] needle = Encoding.ASCII.GetBytes(name + "\0");
                int offset = 0;
                while ((offset = Find(bytes, needle, offset)) >= 0)
                {
                    long candidate = address + offset - 24;
                    if (candidate >= 0x10000 && (candidate & 7) == 0)
                    {
                        try { if (ReadString(candidate) == name) strings[candidate] = name; } catch (InvalidOperationException) { }
                    }
                    offset++;
                }
            }
        });
        if (strings.Count == 0) throw new InvalidOperationException("Battleship fire mission not found. Load its fire-fighting checkpoint, then enable F7.");
        if (strings.Count > 128) throw new InvalidOperationException("Too many mission string candidates. Restart the game before retrying.");
        var ships = new Dictionary<long, State>();
        var fires = new Dictionary<long, State>();
        Scan(regions, delegate(long address, byte[] bytes)
        {
            foreach (KeyValuePair<long, string> item in strings)
            {
                byte[] needle = BitConverter.GetBytes(item.Key);
                int offset = 0;
                while ((offset = Find(bytes, needle, offset)) >= 0)
                {
                    long global = address + offset - 16;
                    if (global >= 0x10000 && (global & 7) == 0)
                    {
                        try
                        {
                            byte[] raw = Read(global, 40);
                            if (BitConverter.ToInt32(raw, 8) == 5 && BitConverter.ToInt32(raw, 24) == 4)
                            {
                                long table = BitConverter.ToInt64(raw, 0);
                                Dictionary<string, Field> fields = ReadTable(table);
                                if (item.Value == "bship_data")
                                {
                                    RequireNumber(fields, "hp_max", 25000); RequireNumber(fields, "damage_resist", 10); RequireNumber(fields, "bonus_time_max", 600);
                                    ships[global] = new State { ShipGlobal = global, ShipTable = table, Damage = GetField(fields, "damage", 3).Address };
                                }
                                else
                                {
                                    RequireNumber(fields, "bship_fire_max", 5); RequireNumber(fields, "city_fire_max", 5); RequireNumber(fields, "fire_nonactive_max_time", 4500);
                                    fires[global] = new State { FireGlobal = global, FireTable = table, FireStep = GetField(fields, "fire_sub_time_point", 3).Address };
                                }
                            }
                        }
                        catch (InvalidOperationException) { }
                    }
                    offset++;
                }
            }
        });
        // Multiple script environments can contain these names. Refuse ambiguity.
        if (ships.Count != 1 || fires.Count != 1)
            throw new InvalidOperationException("Could not identify one active battleship fire mission. Reload its checkpoint, then retry F7.");
        State result = null, fireResult = null;
        foreach (State candidate in ships.Values) result = candidate;
        foreach (State candidate in fires.Values) fireResult = candidate;
        result.FireGlobal = fireResult.FireGlobal; result.FireTable = fireResult.FireTable; result.FireStep = fireResult.FireStep;
        result.Pid = engine.ProcessId; result.Creation = engine.ProcessCreationTime; result.ImageBase = engine.ImageBase;
        float damage, step;
        Validate(result, out damage, out step);
        return result;
    }

    private Dictionary<string, Field> ReadTable(long address)
    {
        byte[] header = Read(address, 64);
        if ((address & 7) != 0 || header[8] != 5 || header[11] > 14)
            throw new InvalidOperationException("Invalid mission Lua table.");
        int count = 1 << header[11];
        long nodes = BitConverter.ToInt64(header, 32);
        if ((nodes & 7) != 0) throw new InvalidOperationException("Invalid mission Lua node array.");
        byte[] raw = Read(nodes, checked(count * 40));
        var fields = new Dictionary<string, Field>(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            int at = i * 40;
            int type = BitConverter.ToInt32(raw, at + 8);
            if (type == 0 || BitConverter.ToInt32(raw, at + 24) != 4) continue;
            string name;
            try { name = ReadString(BitConverter.ToInt64(raw, at + 16)); }
            catch (MissionReadException) { throw; }
            catch (InvalidOperationException) { continue; }
            if (fields.ContainsKey(name)) throw new InvalidOperationException("Duplicate mission Lua field.");
            fields.Add(name, new Field { Address = nodes + at, Type = type, Pointer = BitConverter.ToInt64(raw, at), Number = BitConverter.ToSingle(raw, at) });
        }
        return fields;
    }

    private string ReadString(long address)
    {
        byte[] header = Read(address, 24);
        long length = BitConverter.ToInt64(header, 16);
        if ((address & 7) != 0 || header[8] != 4 || length <= 0 || length > 128)
            throw new InvalidOperationException("Invalid mission Lua string.");
        byte[] text = Read(address + 24, checked((int)length + 1));
        if (text[text.Length - 1] != 0) throw new InvalidOperationException("Invalid mission string terminator.");
        return Encoding.UTF8.GetString(text, 0, text.Length - 1);
    }
    private byte[] Read(long address, int length)
    {
        if (address < 0x10000 || address >= 0x7FFFFFFF0000L || length < 1 || length > 16777216)
            throw new InvalidOperationException("Invalid mission data address.");
        try { return engine.Read(address, length); }
        catch (Win32Exception ex) { throw new MissionReadException(ex); }
    }
    private static Field GetField(Dictionary<string, Field> table, string name, int type)
    {
        Field field;
        if (!table.TryGetValue(name, out field) || field.Type != type)
            throw new InvalidOperationException("The mission's " + name + " field is unavailable.");
        return field;
    }
    private static float Number(Dictionary<string, Field> table, string name) { return GetField(table, name, 3).Number; }
    private static void RequireNumber(Dictionary<string, Field> table, string name, float expected)
    {
        if (Number(table, name) != expected) throw new InvalidOperationException("Mission constants do not match the battleship fire mission.");
    }

    private List<Region> Regions()
    {
        IntPtr process = OpenProcess(0x0400, false, engine.ProcessId);
        if (process == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot inspect game memory regions.");
        var result = new List<Region>();
        try
        {
            // Scan only the canonical PS4 guest heap. The runtime maps aliases
            // elsewhere; scanning those would duplicate mission candidates.
            const long heapStart = 0x1000000000L;
            const long heapEnd = 0x1200000000L;
            long address = heapStart;
            while (address < heapEnd)
            {
                MemoryInfo info;
                if (VirtualQueryEx(process, new IntPtr(address), out info, new UIntPtr((uint)Marshal.SizeOf(typeof(MemoryInfo)))) == UIntPtr.Zero) break;
                if (info.RegionSize > (ulong)Int64.MaxValue || info.BaseAddress > Int64.MaxValue - (long)info.RegionSize) break;
                long next = info.BaseAddress + (long)info.RegionSize;
                if (next <= address) break;
                uint access = info.Protect & 255;
                if (info.State == 0x1000 && (info.Type == 0x20000 || info.Type == 0x40000) && (info.Protect & 0x100) == 0
                    && (access == 2 || access == 4 || access == 8 || access == 0x20 || access == 0x40 || access == 0x80))
                {
                    long start = Math.Max(heapStart, info.BaseAddress);
                    long stop = Math.Min(heapEnd, next);
                    if (stop > start) result.Add(new Region { Start = start, Length = stop - start });
                }
                address = next;
            }
        }
        finally { CloseHandle(process); }
        return result;
    }
    private void Scan(List<Region> regions, Action<long, byte[]> inspect)
    {
        const int chunk = 4 * 1024 * 1024;
        foreach (Region region in regions)
            for (long offset = 0; offset < region.Length; offset += chunk)
            {
                byte[] bytes;
                try { bytes = Read(region.Start + offset, (int)Math.Min(chunk + 128L, region.Length - offset)); }
                catch (InvalidOperationException) { continue; }
                inspect(region.Start + offset, bytes);
            }
    }
    private static int Find(byte[] data, byte[] needle, int start)
    {
        int limit = data.Length - needle.Length;
        for (int i = start; i <= limit; i++)
        {
            if (data[i] != needle[0]) continue;
            int j = 1;
            while (j < needle.Length && data[i + j] == needle[j]) j++;
            if (j == needle.Length) return i;
        }
        return -1;
    }

    private void SaveJournal(State state)
    {
        string text = "Format=1\r\nPid=" + state.Pid + "\r\nCreation=" + state.Creation + "\r\nImageBase=" + state.ImageBase
            + "\r\nShipGlobal=" + state.ShipGlobal + "\r\nShipTable=" + state.ShipTable + "\r\nFireGlobal=" + state.FireGlobal
            + "\r\nFireTable=" + state.FireTable + "\r\nDamage=" + state.Damage + "\r\nFireStep=" + state.FireStep
            + "\r\nDamageBefore=1\r\nFireStepBefore=1\r\n";
        string temporary = journalPath + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            stream.Write(bytes, 0, bytes.Length); stream.Flush(true);
        }
        if (File.Exists(journalPath)) File.Replace(temporary, journalPath, null);
        else File.Move(temporary, journalPath);
    }
    private State ReadJournal()
    {
        try
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string line in File.ReadAllLines(journalPath))
            {
                int equals = line.IndexOf('=');
                if (equals > 0) values.Add(line.Substring(0, equals), line.Substring(equals + 1));
            }
            if (values["Format"] != "1" || values["DamageBefore"] != "1" || values["FireStepBefore"] != "1") throw new FormatException();
            return new State { Pid = checked((int)Parse(values, "Pid")), Creation = Parse(values, "Creation"), ImageBase = Parse(values, "ImageBase"),
                ShipGlobal = Parse(values, "ShipGlobal"), ShipTable = Parse(values, "ShipTable"), FireGlobal = Parse(values, "FireGlobal"), FireTable = Parse(values, "FireTable"),
                Damage = Parse(values, "Damage"), FireStep = Parse(values, "FireStep") };
        }
        catch (Exception ex) { throw new InvalidOperationException("The battleship recovery journal is unreadable. Keep it for recovery and restart the game.", ex); }
    }
    private static long Parse(Dictionary<string, string> values, string key) { return Int64.Parse(values[key], CultureInfo.InvariantCulture); }
    private void DeleteJournal() { if (File.Exists(journalPath)) File.Delete(journalPath); }
    private void ClearOwnership() { DeleteJournal(); owned = null; Enabled = false; }
    private static bool Equal(byte[] a, byte[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
        return true;
    }
    private static byte[] Hex(string value)
    {
        byte[] result = new byte[value.Length / 2];
        for (int i = 0; i < result.Length; i++) result[i] = Byte.Parse(value.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return result;
    }
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            Restore();
            disposed = true;
        }
    }
}
