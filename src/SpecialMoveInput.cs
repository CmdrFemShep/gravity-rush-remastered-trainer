using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

// Uses the supported runtime's existing scripted-pad buffer. It installs no code.
public sealed class SpecialMoveInput : IDisposable
{
    private const string RuntimeHash = "7AF1A5CA49A949635BE028C7B890FD096E493C9EF204FFE9B7CC77FF7E61EBA8";
    private const int InputLength = 24;
    // COFF hold_after_capture in the hash-pinned runtime; also blocks the port's own menu.
    private const long CaptureLatchRva = 0x11E160C;
    private readonly TrainerEngine engine;
    private readonly object stateGate = new object();
    private readonly object operationGate = new object();
    private readonly string journalPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "special-input-session.txt");
    private CancellationTokenSource cancellation;
    private Task running;
    private Binding binding;
    private bool disposed;

    private sealed class Binding
    {
        internal int Pid;
        internal long Creation;
        internal long RuntimeBase;
        internal long Address;
    }

    private sealed class Journal
    {
        internal Binding Owner;
        internal byte[] Original;
        internal byte[] Last;
        internal byte[] Candidate;
    }

    public SpecialMoveInput(TrainerEngine engine)
    {
        if (engine == null) throw new ArgumentNullException("engine");
        this.engine = engine;
    }

    // Call after Attach, before accepting shortcuts. Recovery never presses a button.
    public void Recover()
    {
        lock (operationGate)
        {
            ThrowIfDisposed();
            if (!File.Exists(journalPath)) return;
            Journal journal = ReadJournal();
            if (!SameProcessAlive(journal.Owner.Pid, journal.Owner.Creation))
            {
                File.Delete(journalPath);
                return;
            }
            Binding current = GetBinding();
            ValidateJournalOwner(journal, current);
            Restore(journal, current);
        }
    }

    public Task TriggerMicroAsync(Func<bool> isGameForeground)
    {
        if (isGameForeground == null) throw new ArgumentNullException("isGameForeground");
        lock (stateGate)
        {
            ThrowIfDisposed();
            if (running != null && !running.IsCompleted)
                throw new InvalidOperationException("The special-move shortcut is already running.");
            if (cancellation != null) cancellation.Dispose();
            cancellation = new CancellationTokenSource();
            CancellationToken token = cancellation.Token;
            running = Task.Factory.StartNew(delegate { RunMicro(token, isGameForeground); },
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            return running;
        }
    }

    public void Cancel()
    {
        lock (stateGate) { if (cancellation != null) cancellation.Cancel(); }
    }

    private void RunMicro(CancellationToken token, Func<bool> foreground)
    {
        lock (operationGate)
        {
            ThrowIfDisposed();
            token.ThrowIfCancellationRequested();
            Binding current = GetBinding();
            if (File.Exists(journalPath))
            {
                Journal previous = ReadJournal();
                if (!SameProcessAlive(previous.Owner.Pid, previous.Owner.Creation)) File.Delete(journalPath);
                else { ValidateJournalOwner(previous, current); Restore(previous, current); }
            }
            EnsureCanCast(current, token, foreground);
            byte[] original = engine.Read(current.Address, InputLength);
            if (!Equal(original, Neutral()))
                throw new InvalidOperationException("Scripted controller input is already active. Release it before using F6.");
            Journal journal = new Journal { Owner = current, Original = original, Last = original, Candidate = original };
            Exception failure = null;
            bool journalStarted = false;
            try
            {
                // Durable intent precedes every write, including the first direction-only phase.
                WriteJournal(journal);
                journalStarted = true;
                Phase(journal, Direction(false), current, token, foreground);
                Delay(100, current, token, foreground);
                Phase(journal, Direction(true), current, token, foreground);
                Delay(120, current, token, foreground);
                Phase(journal, Direction(false), current, token, foreground);
                Delay(80, current, token, foreground);
            }
            catch (Exception ex) { failure = ex; }
            finally
            {
                if (journalStarted)
                {
                    try { Restore(journal, current); }
                    catch (Exception cleanup)
                    {
                        failure = Combine(failure, new InvalidOperationException(
                            "The shortcut could not release its controller override. Reattach the trainer to recover it, or close the game.", cleanup));
                    }
                }
            }
            if (failure != null) throw failure;
        }
    }

    private void Phase(Journal journal, byte[] next, Binding current, CancellationToken token, Func<bool> foreground)
    {
        EnsureCanCast(current, token, foreground);
        byte[] expected = journal.Candidate;
        journal.Last = expected;
        journal.Candidate = next;
        WriteJournal(journal);
        // Engine revalidates expected bytes after suspending, rolls back a failed write,
        // and resumes in finally. Delays never run while the game is suspended.
        engine.InputDataPatch(current.Address, expected, next);
    }

    private void Delay(int milliseconds, Binding current, CancellationToken token, Func<bool> foreground)
    {
        int elapsed = 0;
        while (elapsed < milliseconds)
        {
            int slice = Math.Min(20, milliseconds - elapsed);
            if (token.WaitHandle.WaitOne(slice)) token.ThrowIfCancellationRequested();
            elapsed += slice;
            EnsureCanCast(current, token, foreground);
        }
    }

    private void EnsureCanCast(Binding current, CancellationToken token, Func<bool> foreground)
    {
        token.ThrowIfCancellationRequested();
        ValidateCurrent(current);
        if (!foreground()) throw new InvalidOperationException("Return to the game before using F6.");
        if (BitConverter.ToInt32(engine.Read(current.RuntimeBase + CaptureLatchRva, 4), 0) != 0)
            throw new InvalidOperationException("Close the port's settings overlay and release the controller buttons before using F6.");
        long player = BitConverter.ToInt64(engine.Read(engine.ImageBase + 0x1ED5288, 8), 0);
        if (player < 0x10000 || (player & 7) != 0
            || BitConverter.ToInt64(engine.Read(player, 8), 0) != engine.ImageBase + 0x16CA310
            || BitConverter.ToInt32(engine.Read(player + 0x240, 4), 0) < 3)
            throw new InvalidOperationException("The player is not ready. Load your save and return to gameplay.");
        uint restrictions = BitConverter.ToUInt32(engine.Read(player + 0x19FC, 4), 0)
            | BitConverter.ToUInt32(engine.Read(player + 0x1A00, 4), 0)
            | BitConverter.ToUInt32(engine.Read(engine.ImageBase + 0x1ED5190, 4), 0);
        if ((restrictions & 1) != 0)
            throw new InvalidOperationException("Resume gameplay and close menus before using F6.");
        if ((restrictions & 0x4000) != 0)
            throw new InvalidOperationException("Micro Black Hole is blocked in this scene. Return to normal gameplay before using F6.");
    }

    private Binding GetBinding()
    {
        if (!engine.IsAttached) throw new InvalidOperationException("Attach the trainer to the game first.");
        int pid = engine.ProcessId;
        long creation = engine.ProcessCreationTime;
        using (Process process = Process.GetProcessById(pid))
        {
            if (process.StartTime.ToUniversalTime().ToFileTimeUtc() != creation)
                throw new InvalidOperationException("The game session changed. Attach again.");
            long moduleBase = process.MainModule.BaseAddress.ToInt64();
            if (binding != null && binding.Pid == pid && binding.Creation == creation && binding.RuntimeBase == moduleBase)
                return binding;
            string executable = process.MainModule.FileName;
            if (!String.Equals(Path.GetFileName(executable), "gravityrush-runtime.exe", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("This is not the supported Gravity Rush runtime.");
            byte[] file = File.ReadAllBytes(executable);
            string hash;
            using (SHA256 sha = SHA256.Create()) hash = ToHex(sha.ComputeHash(file));
            if (!String.Equals(hash, RuntimeHash, StringComparison.Ordinal))
                throw new InvalidOperationException("The F6 shortcut does not support this runtime build. Other trainer features remain available.");
            long rva = FindInjectedRva(file);
            byte[] liveHeader = engine.Read(moduleBase, 2);
            if (liveHeader[0] != (byte)'M' || liveHeader[1] != (byte)'Z')
                throw new InvalidOperationException("The runtime module could not be verified.");
            binding = new Binding { Pid = pid, Creation = creation, RuntimeBase = moduleBase, Address = checked(moduleBase + rva) };
            return binding;
        }
    }

    private void ValidateCurrent(Binding expected)
    {
        if (!engine.IsAttached || engine.ProcessId != expected.Pid || engine.ProcessCreationTime != expected.Creation)
            throw new InvalidOperationException("The game session changed. The shortcut was stopped.");
    }

    private void Restore(Journal journal, Binding current)
    {
        ValidateCurrent(current);
        ValidateJournalOwner(journal, current);
        byte[] actual = engine.Read(current.Address, InputLength);
        if (!Equal(actual, journal.Original))
        {
            if (!PrefixWrite(actual, journal.Last, journal.Candidate))
                throw new InvalidOperationException("Controller override data changed outside this trainer; it was left untouched.");
            journal.Last = actual;
            journal.Candidate = journal.Original;
            Exception audit = null;
            try { WriteJournal(journal); }
            catch (Exception ex) { audit = ex; }
            // Releasing held buttons takes priority if the disk fills during cleanup.
            engine.InputDataPatch(current.Address, actual, journal.Original);
            if (!Equal(engine.Read(current.Address, InputLength), journal.Original))
                throw new InvalidOperationException("The controller override release could not be verified.");
            if (audit != null)
            {
                // The previous journal also accepts an already-neutral buffer on recovery.
                try { File.Delete(journalPath); }
                catch (Exception delete) { throw Combine(audit, delete); }
                return;
            }
        }
        File.Delete(journalPath);
    }

    private void ValidateJournalOwner(Journal journal, Binding current)
    {
        if (journal.Owner.Pid != current.Pid || journal.Owner.Creation != current.Creation
            || journal.Owner.RuntimeBase != current.RuntimeBase || journal.Owner.Address != current.Address
            || !Equal(journal.Original, Neutral()) || !RecoverableState(journal.Last) || !LegalState(journal.Candidate))
            throw new InvalidOperationException("The controller recovery record does not match this runtime. No controller data was changed.");
    }

    private void WriteJournal(Journal journal)
    {
        string contents = "Format=1\r\nHash=" + RuntimeHash
            + "\r\nPid=" + journal.Owner.Pid.ToString(CultureInfo.InvariantCulture)
            + "\r\nCreation=" + journal.Owner.Creation.ToString(CultureInfo.InvariantCulture)
            + "\r\nRuntimeBase=" + journal.Owner.RuntimeBase.ToString(CultureInfo.InvariantCulture)
            + "\r\nAddress=" + journal.Owner.Address.ToString(CultureInfo.InvariantCulture)
            + "\r\nOriginal=" + ToHex(journal.Original) + "\r\nLast=" + ToHex(journal.Last)
            + "\r\nCandidate=" + ToHex(journal.Candidate) + "\r\n";
        string temporary = journalPath + ".tmp";
        using (FileStream stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            byte[] bytes = Encoding.UTF8.GetBytes(contents);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(true);
        }
        if (File.Exists(journalPath)) File.Replace(temporary, journalPath, null);
        else File.Move(temporary, journalPath);
    }

    private Journal ReadJournal()
    {
        try
        {
            if (new FileInfo(journalPath).Length > 4096) throw new InvalidDataException();
            Dictionary<string, string> fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string line in File.ReadAllLines(journalPath))
            {
                int split = line.IndexOf('=');
                if (split > 0) fields.Add(line.Substring(0, split), line.Substring(split + 1));
            }
            if (fields["Format"] != "1" || fields["Hash"] != RuntimeHash) throw new InvalidDataException();
            Journal result = new Journal
            {
                Owner = new Binding
                {
                    Pid = Int32.Parse(fields["Pid"], CultureInfo.InvariantCulture),
                    Creation = Int64.Parse(fields["Creation"], CultureInfo.InvariantCulture),
                    RuntimeBase = Int64.Parse(fields["RuntimeBase"], CultureInfo.InvariantCulture),
                    Address = Int64.Parse(fields["Address"], CultureInfo.InvariantCulture)
                },
                Original = FromHex(fields["Original"]), Last = FromHex(fields["Last"]), Candidate = FromHex(fields["Candidate"])
            };
            if (result.Owner.Pid <= 0 || result.Owner.Creation <= 0 || !Equal(result.Original, Neutral())
                || !RecoverableState(result.Last) || !LegalState(result.Candidate)) throw new InvalidDataException();
            return result;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("The controller recovery record could not be read. Close the game before removing special-input-session.txt.", ex);
        }
    }

    private static long FindInjectedRva(byte[] file)
    {
        int pe = checked((int)U32(file, 0x3C));
        if (U32(file, pe) != 0x00004550 || U16(file, pe + 4) != 0x8664 || U16(file, pe + 24) != 0x20B)
            throw new InvalidDataException("The runtime is not a supported x64 PE executable.");
        int sections = U16(file, pe + 6), optionalSize = U16(file, pe + 20);
        int symbols = checked((int)U32(file, pe + 12)), count = checked((int)U32(file, pe + 16));
        int strings = checked(symbols + count * 18);
        if (sections < 1 || sections > 96 || count < 1 || count > 1000000 || strings < 0 || strings + 4 > file.Length)
            throw new InvalidDataException("The runtime symbol table could not be verified.");
        int stringSize = checked((int)U32(file, strings));
        if (stringSize < 4 || (long)strings + stringSize > file.Length) throw new InvalidDataException("Invalid runtime string table.");
        int found = 0;
        long result = 0;
        for (int i = 0; i < count; )
        {
            int at = checked(symbols + i * 18);
            if (at < 0 || at + 18 > strings) throw new InvalidDataException("Invalid runtime symbol.");
            string name;
            if (U32(file, at) == 0)
            {
                int offset = checked((int)U32(file, at + 4));
                if (offset < 4 || offset >= stringSize) throw new InvalidDataException("Invalid symbol name.");
                int end = strings + offset;
                while (end < strings + stringSize && file[end] != 0) ++end;
                if (end == strings + stringSize) throw new InvalidDataException("Unterminated symbol name.");
                name = Encoding.ASCII.GetString(file, strings + offset, end - strings - offset);
            }
            else name = Encoding.ASCII.GetString(file, at, 8).TrimEnd('\0');
            int aux = file[at + 17];
            if (i + 1 + aux > count) throw new InvalidDataException("Invalid auxiliary symbols.");
            if (name == "injected")
            {
                int section = U16(file, at + 12);
                if (section < 1 || section > sections) throw new InvalidDataException("Invalid input-buffer section.");
                int sectionAt = checked(pe + 24 + optionalSize + (section - 1) * 40);
                string sectionName = Encoding.ASCII.GetString(file, sectionAt, 8).TrimEnd('\0');
                uint value = U32(file, at + 8), rva = U32(file, sectionAt + 12), rawSize = U32(file, sectionAt + 16), raw = U32(file, sectionAt + 20);
                if (sectionName != ".data" || (long)value + InputLength > rawSize || (long)raw + value + InputLength > file.Length)
                    throw new InvalidDataException("The scripted-pad buffer is outside runtime data.");
                byte[] initial = new byte[InputLength];
                Array.Copy(file, checked((int)(raw + value)), initial, 0, InputLength);
                if (!Equal(initial, Neutral())) throw new InvalidDataException("The runtime input-buffer layout differs.");
                result = checked((long)rva + value);
                ++found;
            }
            i += 1 + aux;
        }
        if (found != 1 || result != 0xB1C350) throw new InvalidDataException("The supported scripted-pad symbol was not found.");
        return result;
    }

    private static byte[] Neutral() { return State(0, -1, -1); }
    private static byte[] Direction(bool triangle) { return State(triangle ? 0x1000 : 0, 128, 255); }
    private static byte[] State(int buttons, int x, int y)
    {
        byte[] bytes = new byte[InputLength];
        int[] values = { buttons, x, y, -1, -1, -1 };
        for (int i = 0; i < values.Length; ++i) Array.Copy(BitConverter.GetBytes(values[i]), 0, bytes, i * 4, 4);
        return bytes;
    }
    private static bool LegalState(byte[] value)
    { return Equal(value, Neutral()) || Equal(value, Direction(false)) || Equal(value, Direction(true)); }
    private static bool RecoverableState(byte[] value)
    {
        byte[][] states = { Neutral(), Direction(false), Direction(true) };
        foreach (byte[] before in states)
            foreach (byte[] after in states)
                if (PrefixWrite(value, before, after)) return true;
        return false;
    }
    private static bool PrefixWrite(byte[] actual, byte[] before, byte[] after)
    {
        if (actual.Length != InputLength || before.Length != InputLength || after.Length != InputLength) return false;
        for (int split = 0; split <= InputLength; ++split)
        {
            bool match = true;
            for (int i = 0; i < InputLength; ++i) if (actual[i] != (i < split ? after[i] : before[i])) { match = false; break; }
            if (match) return true;
        }
        return false;
    }
    private static bool SameProcessAlive(int pid, long creation)
    {
        try { using (Process process = Process.GetProcessById(pid)) return !process.HasExited && process.StartTime.ToUniversalTime().ToFileTimeUtc() == creation; }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        // Access failures preserve the journal instead of assuming the game exited.
    }
    private static ushort U16(byte[] bytes, int offset)
    { if (offset < 0 || (long)offset + 2 > bytes.Length) throw new InvalidDataException(); return BitConverter.ToUInt16(bytes, offset); }
    private static uint U32(byte[] bytes, int offset)
    { if (offset < 0 || (long)offset + 4 > bytes.Length) throw new InvalidDataException(); return BitConverter.ToUInt32(bytes, offset); }
    private static bool Equal(byte[] first, byte[] second)
    {
        if (first == null || second == null || first.Length != second.Length) return false;
        for (int i = 0; i < first.Length; ++i) if (first[i] != second[i]) return false;
        return true;
    }
    private static string ToHex(byte[] bytes) { return BitConverter.ToString(bytes).Replace("-", ""); }
    private static byte[] FromHex(string text)
    {
        if (text.Length != InputLength * 2) throw new InvalidDataException();
        byte[] bytes = new byte[InputLength];
        for (int i = 0; i < bytes.Length; ++i) bytes[i] = Byte.Parse(text.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return bytes;
    }
    private static Exception Combine(Exception first, Exception second)
    { return first == null ? second : new InvalidOperationException(first.Message + " " + second.Message, first); }
    private void ThrowIfDisposed() { if (disposed) throw new ObjectDisposedException("SpecialMoveInput"); }

    public void Dispose()
    {
        Task pending;
        lock (stateGate)
        {
            if (disposed) return;
            if (cancellation != null) cancellation.Cancel();
            pending = running;
        }
        if (pending != null && !pending.IsCompleted)
        {
            try { if (!pending.Wait(2000)) throw new InvalidOperationException("The controller shortcut is still stopping. Wait briefly, then close again."); }
            catch (AggregateException) { /* Recovery below independently verifies release. */ }
        }
        lock (operationGate)
        {
            if (File.Exists(journalPath)) Recover();
            lock (stateGate)
            {
                if (cancellation != null) { cancellation.Dispose(); cancellation = null; }
                disposed = true;
            }
        }
    }
}
