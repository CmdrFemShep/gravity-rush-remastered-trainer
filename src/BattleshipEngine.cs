using System;
using System.Collections.Generic;

public sealed partial class TrainerEngine
{
    // Mission values are changed together while the game is stopped. The
    // validator re-resolves table identity before any data is written.
    internal void DataBatchPatch(long[] addresses, byte[][] expected, byte[][] replacement, Action validate)
    {
        lock (gate)
        {
            EnsureAttached();
            if (addresses == null || expected == null || replacement == null || addresses.Length == 0
                || addresses.Length != expected.Length || addresses.Length != replacement.Length)
                throw new ArgumentException("Invalid mission data batch.");
            for (int i = 0; i < addresses.Length; i++)
            {
                if (expected[i] == null || replacement[i] == null || expected[i].Length != 4 || replacement[i].Length != 4)
                    throw new ArgumentException("Mission values must contain four bytes.");
            }
            int suspended = Native.NtSuspendProcess(handle);
            if (suspended < 0) throw NtError("Cannot pause the game to update the battleship freeze", suspended);
            Exception failure = null;
            int attempted = -1;
            uint[] oldProtection = new uint[addresses.Length];
            bool[] protectedSites = new bool[addresses.Length];
            try
            {
                if (validate != null) validate();
                for (int i = 0; i < addresses.Length; i++)
                {
                    if (!Equal(Read(addresses[i], 4), expected[i]))
                        throw new InvalidOperationException("Mission values changed before the freeze update. Nothing was written.");
                }
                // The port can read-protect guest heap pages for GPU fault
                // tracking. Preserve and restore their exact protection.
                for (int i = 0; i < addresses.Length; i++)
                {
                    if (!Native.VirtualProtectEx(handle, new IntPtr(addresses[i]), new UIntPtr(4), 0x04, out oldProtection[i]))
                        throw Win32("Cannot unlock the battleship data page");
                    protectedSites[i] = true;
                }
                for (int i = 0; i < addresses.Length; i++)
                {
                    attempted = i;
                    WriteExact(addresses[i], replacement[i]);
                }
                for (int i = 0; i < addresses.Length; i++)
                    if (!Equal(Read(addresses[i], 4), replacement[i]))
                        throw new InvalidOperationException("Mission freeze readback failed; restoring the previous values.");
            }
            catch (Exception ex)
            {
                failure = ex;
                for (int i = attempted; i >= 0; i--)
                {
                    try
                    {
                        WriteExact(addresses[i], expected[i]);
                        if (!Equal(Read(addresses[i], 4), expected[i]))
                            throw new InvalidOperationException("Mission freeze rollback could not be verified.");
                    }
                    catch (Exception rollback) { failure = Combine(failure, rollback); }
                }
            }
            finally
            {
                for (int i = addresses.Length - 1; i >= 0; i--)
                {
                    if (!protectedSites[i]) continue;
                    uint ignored;
                    if (!Native.VirtualProtectEx(handle, new IntPtr(addresses[i]), new UIntPtr(4), oldProtection[i], out ignored))
                        failure = Combine(failure, Win32("Cannot restore the battleship data page protection"));
                }
                int resumed = Native.NtResumeProcess(handle);
                if (resumed < 0) failure = Combine(failure, NtError("The game could not be resumed", resumed));
            }
            if (failure != null) throw failure;
        }
    }
}
